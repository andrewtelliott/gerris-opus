#!/usr/bin/env bash
# Official benchmark run for G-300..G-309 (G-304 excluded: manual scroll). Unattended; run on a quiet machine.
# Usage: bench/run-official.sh [--dry-run]
#   Writes docs/benchmarks/results/<date>-<machine>.json (raw results) and .md (table with target and verdict).
#   Raw step output and logs live in artifacts/bench/official/<date>-<machine>/ (git-ignored).
#   LOAD_MAX overrides the 1-minute load limit (default: cores x 0.25, the same limit the harness uses for verdicts).
# Exit: 0 all steps ran, 1 some step failed (see table), 3 load too high, 4 AOT publish failed (run aborted).
set -uo pipefail
cd "$(dirname "$0")/.."

dry_run=0
[[ "${1:-}" == "--dry-run" ]] && dry_run=1

date_tag="$(date '+%Y-%m-%d')"
machine="$(scutil --get ComputerName 2>/dev/null || hostname -s)"
machine="$(printf '%s' "$machine" | tr -cs 'A-Za-z0-9' '-' | sed 's/^-//; s/-$//')"
run_tag="${date_tag}-${machine}"
work="artifacts/bench/official/${run_tag}"
results_json="docs/benchmarks/results/${run_tag}.json"
results_md="docs/benchmarks/results/${run_tag}.md"
aot_dir="artifacts/bench/official/aot"
fx="artifacts/bench/fx"
cores="$(sysctl -n hw.ncpu)"
load_max="${LOAD_MAX:-$(awk "BEGIN { print $cores * 0.25 }")}"
load_now="$(sysctl -n vm.loadavg | awk '{print $2}')"
B=(./scripts/dotnet bench/Gerris.Bench/bin/Release/net10.0/Gerris.Bench.dll)
P=(./scripts/dotnet run --project bench/Gerris.Benchmarks -c Release --no-build --)

# Planned steps and their settle/window times. The total is an estimate from these numbers, not a measurement.
# launch 20 x (5 s settle + ~3 s start) + idle 10 s settle + 60 s window + typing 3 x 200 keys (~1 min each, guess)
# + engine-cycles 3000 + 1500 cycles at ~0.14 s/cycle (measured on G-308) + workspace probe ~1 min + concurrent ~1 min
# + AOT publish 3-5 min (guess) + fixture generation ~1 min if missing.
estimate_min=30
echo "Official run ${run_tag}: estimated total about ${estimate_min} minutes (estimate, not measured)."
echo "Machine: ${machine}, ${cores} cores, load1 ${load_now}, limit ${load_max} (cores x 0.25)."
if awk "BEGIN { exit !($load_now >= $load_max) }"; then
  echo "Load ${load_now} is at or above the limit ${load_max}. Stop other work and rerun."
  exit 3
fi
if [[ $dry_run == 1 ]]; then
  echo "Dry run: steps would be build, AOT publish, launch (G-300/G-302), typing (G-303, G-305), workspace (G-306),"
  echo "idle (G-307), engine-cycles shared/lsp (G-308), concurrent (G-309). Nothing ran."
  exit 0
fi

mkdir -p "$work" docs/benchmarks/results
status_file="$work/status.tsv"
: > "$status_file"

# run_step <id> <log-name> <cmd...>: stdout to $work/<log-name>.out, stderr to .err; records exit code and load.
run_step() {
  local id="$1" name="$2"; shift 2
  local load; load="$(sysctl -n vm.loadavg | awk '{print $2}')"
  echo "[$(date '+%H:%M:%S')] $id start (load1 $load)"
  "$@" >"$work/$name.out" 2>"$work/$name.err"
  local code=$?
  printf '%s\t%s\t%s\n' "$id" "$code" "$load" >> "$status_file"
  echo "[$(date '+%H:%M:%S')] $id exit $code"
  return $code
}

# Build the harnesses once. A failure here stops the run because every step needs them.
run_step build-bench build-bench ./scripts/dotnet build bench/Gerris.Bench -c Release -nologo -v quiet -m:2 || exit 1
run_step build-benchmarks build-benchmarks ./scripts/dotnet build bench/Gerris.Benchmarks -c Release -nologo -v quiet -m:2 || exit 1

# AOT publish of the product. Warnings stay errors (no IlcTreatWarningsAsErrors override): a failure aborts the run.
if ! run_step aot-publish aot-publish ./scripts/dotnet publish src/Gerris.Desktop -c Release -r osx-arm64 -p:PublishAot=true -o "$aot_dir"; then
  echo "AOT publish failed; see $work/aot-publish.err. Aborting: every app step needs the AOT binary."
  exit 4
fi
app="$aot_dir/Gerris"

# Fixtures: generated once, reused on later runs. Large file: 100 MiB; tree: 100k files.
if [[ ! -f "$fx/large-100mib.cs" ]]; then
  run_step fixture-large fixture-large ./scripts/dotnet run --project bench/Gerris.Fixtures -c Release -- generate LargeFile "$fx" || true
fi
if [[ ! -d "$fx/tree100k" ]]; then
  run_step fixture-tree fixture-tree ./scripts/dotnet run --project bench/Gerris.Fixtures -c Release -- generate HundredThousandFileTree "$fx/tree100k" || true
fi
sample="artifacts/bench/official/sample.cs"
[[ -f "$sample" ]] || { mkdir -p "$(dirname "$sample")"; printf 'class Sample\n{\n    int Value() => 1;\n}\n' > "$sample"; }
lsp_ws="artifacts/bench/official/lsp-ws"
mkdir -p "$lsp_ws"
[[ -f "$lsp_ws/a.demo" ]] || printf 'let x\n' > "$lsp_ws/a.demo"

data="$work/data"
mkdir -p "$data"

# G-300 / G-302: empty editor cold start (20 fresh launches) and footprint.
run_step G-300-302 launch "${B[@]}" launch --data-root "$data/launch" --scenario G-302 --runs 20 --settle-ms 5000 \
  --target-ms 1000 --target-mib 100 --label aot-empty --json "$work/launch.json" -- "$app"
# G-303 / G-305: keystroke-to-present on a short file and on the 100 MiB file.
run_step G-303 typing-short "${B[@]}" typing --data-root "$data/typing-short" --scenario G-303 --runs 3 --keys 200 \
  --file "$sample" --target-ms 8 --label typing-short --json "$work/typing-short.json" -- "$app"
run_step G-305 typing-large "${B[@]}" typing --data-root "$data/typing-large" --scenario G-305 --runs 3 --keys 200 \
  --file "$fx/large-100mib.cs" --target-ms 8 --label typing-large100 --json "$work/typing-large.json" -- "$app"
# G-306: 100k-file workspace (walk, match, content search, root listing) as one-pass JSON.
run_step G-306 workspace "${P[@]}" workspace "$fx/tree100k"
# G-307: idle CPU, 10 s settle, 60 s window.
run_step G-307 idle "${B[@]}" idle --data-root "$data/idle" --scenario G-307 --settle-ms 10000 --window-ms 60000 \
  --target-cpu 0.5 --label aot-empty --json "$work/idle.json" -- "$app"
# G-308: 3000 shared-engine cycles (checkpoints every 250) and 1500 LSP-session cycles.
run_step G-308-shared engine-shared "${P[@]}" engine-cycles shared "$sample" "$data/cycles-shared" 3000 250 4096
run_step G-308-lsp engine-lsp "${P[@]}" engine-cycles lsp "$lsp_ws/a.demo" "$data/cycles-lsp" 1500 250 4096
# G-309: concurrent agent and human edits: 4 readers, 5000 edits.
run_step G-309 concurrent "${P[@]}" concurrent "$sample" 4 5000

# Aggregate: raw JSON per step plus the table with target and verdict. Missing or invalid JSON is reported as such.
{
  printf '{"run": "%s", "commit": "%s", "load1Start": %s, "steps": {' "$run_tag" "$(git rev-parse --short HEAD)" "$load_now"
  first=1
  for f in launch typing-short typing-large workspace idle engine-shared engine-lsp concurrent; do
    [[ -f "$work/$f.out" || -f "$work/$f.json" ]] || continue
    src="$work/$f.json"; [[ -f "$src" ]] || src="$work/$f.out"
    [[ $first == 1 ]] || printf ','
    first=0
    printf '"%s": ' "$f"
    if jq -e . "$src" >/dev/null 2>&1; then cat "$src"; else printf 'null'; fi
  done
  printf '}, "status": ['
  awk -F'\t' 'BEGIN{f=1} { if(!f) printf ","; f=0; printf "{\"step\":\"%s\",\"exit\":%s,\"load1\":%s}", $1, $2, $3 }' "$status_file"
  printf ']}\n'
} | jq . > "$results_json"

{
  echo "# Official run ${run_tag}"
  echo
  echo "Commit $(git rev-parse --short HEAD). Raw JSON: \`${results_json}\`. Logs: \`${work}\`."
  echo
  echo "| Task | Metric | Value | Target | Verdict |"
  echo "|---|---|---|---|---|"
  jq -r '
    def fmt(x): if x == null then "n/a" else (x * 100 | round / 100 | tostring) end;
    (.steps.launch // {}) as $l |
    (if $l.samples then
       "| G-300/G-302 | cold first frame median ms | \(fmt($l.samples.firstFrameMs.median)) (p95 \(fmt($l.samples.firstFrameMs.p95))) | \($l.target.firstFrameMs) | \($l.verdict // "n/a") |\n" +
       "| G-300 | empty-editor footprint median MiB | \(fmt($l.samples.footprintMiB.median)) | \($l.target.footprintMiB) | \($l.verdict // "n/a") |"
     else "| G-300/G-302 | launch | not measured | 1000 ms / 100 MiB | fail |" end),
    ((.steps["typing-short"] // {}) as $t |
     if $t.samples then "| G-303 | keystroke p95 ms (short file) | \(fmt($t.samples.keystrokeMs.p95)) | \($t.target.keystrokeP95Ms) | \($t.verdict // "n/a") |"
     else "| G-303 | keystroke | not measured | 8 ms p95 | fail |" end),
    ((.steps["typing-large"] // {}) as $t |
     if $t.samples then "| G-305 | keystroke p95 ms (100 MiB file) | \(fmt($t.samples.keystrokeMs.p95)) | \($t.target.keystrokeP95Ms) | \($t.verdict // "n/a") |"
     else "| G-305 | keystroke (100 MiB) | not measured | 8 ms p95 | fail |" end),
    ((.steps.idle // {}) as $i |
     if $i.samples then "| G-307 | idle tree CPU % of one core | \(fmt($i.samples.treeCpuPercent)) | \($i.target.cpuPercentOfOneCore) | \($i.verdict // "n/a") |"
     else "| G-307 | idle CPU | not measured | 0.5 % | fail |" end),
    (if .steps["engine-shared"] then "| G-308 | shared 3000 cycles: footprint first/last MiB | \(.steps["engine-shared"].checkpoints[0].footprintMiB // "n/a" | tostring | .[0:6]) / \(.steps["engine-shared"].checkpoints[-1].footprintMiB // "n/a" | tostring | .[0:6]) | plateau | probe (no verdict) |" else "| G-308 | shared cycles | not measured | plateau | fail |" end),
    (if .steps["engine-lsp"] then "| G-308 | LSP 1500 cycles: children after close | \(.steps["engine-lsp"].cyclesWithChildAfterClose) cycles with child | 0 | probe (no verdict) |" else "| G-308 | LSP cycles | not measured | 0 | fail |" end),
    (if .steps.concurrent then "| G-309 | edit p95 ms with readers | see JSON | p95 editing latency; stale versions rejected | probe (no verdict) |" else "| G-309 | concurrent | not measured | p95; stale rejected | fail |" end),
    (if .steps.workspace then "| G-306 | 100k file-name search, walk and match ms | see JSON | no eager content load | probe (no verdict) |" else "| G-306 | 100k workspace | not measured | bounded memory | fail |" end)
  ' "$results_json"
  echo
  echo "Not covered by this script: G-301 (mixed-language folder editing: no folder-open driver), G-302 headless/MCP overhead (G-300), G-304 (manual scroll), G-310 (regression gate)."
  echo
  echo "Probe rows have no harness verdict; their numbers are judged in the task report. \`n/a\` means the step failed or the field is missing; see \`${work}/*.err\`."
} > "$results_md"

echo "Wrote ${results_json} and ${results_md}."
jq -e '[.status[] | select(.exit != 0)] | length == 0' "$results_json" >/dev/null && exit 0 || exit 1
