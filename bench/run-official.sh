#!/usr/bin/env bash
# Official benchmark run for G-300..G-309 (G-304 excluded: manual scroll). Unattended; run on a quiet machine.
# Usage: bench/run-official.sh [--dry-run]
#   Writes docs/benchmarks/results/<date>-<machine>.json (raw results) and .md (table with target and verdict).
#   Raw step output and logs live in artifacts/bench/official/<date>-<machine>/ (git-ignored).
#   LOAD_MAX overrides the 1-minute load limit (default: cores x 0.25, the same limit the harness uses for verdicts).
#   BENCH_QUICK=1 runs every step with tiny counts to prove the script runs unattended. Results then go to
#   artifacts/bench/official/quick-results/ and are not official numbers.
# Exit: 0 all steps ran, 1 some step failed (see table), 3 load too high, 4 AOT publish failed (run aborted).
set -uo pipefail
cd "$(dirname "$0")/.."

dry_run=0
[[ "${1:-}" == "--dry-run" ]] && dry_run=1
quick="${BENCH_QUICK:-0}"

date_tag="$(date '+%Y-%m-%d')"
machine="$(scutil --get ComputerName 2>/dev/null || hostname -s)"
machine="$(printf '%s' "$machine" | tr -cs 'A-Za-z0-9' '-' | sed 's/^-//; s/-$//')"
run_tag="${date_tag}-${machine}"
work="artifacts/bench/official/${run_tag}"
if [[ "$quick" == 1 ]]; then
  results_dir="artifacts/bench/official/quick-results"
  results_json="$results_dir/${run_tag}.json"
  results_md="$results_dir/${run_tag}.md"
else
  results_dir="docs/benchmarks/results"
  results_json="$results_dir/${run_tag}.json"
  results_md="$results_dir/${run_tag}.md"
fi
aot_dir="artifacts/bench/official/aot"
headless_dir="artifacts/bench/official/headless-aot"
headless="$headless_dir/gerris-headless"
fx="artifacts/bench/fx"
cores="$(sysctl -n hw.ncpu)"
load_max="${LOAD_MAX:-$(awk "BEGIN { print $cores * 0.25 }")}"
load_now="$(sysctl -n vm.loadavg | awk '{print $2}')"
B=(./scripts/dotnet bench/Gerris.Bench/bin/Release/net10.0/Gerris.Bench.dll)
P=(./scripts/dotnet run --project bench/Gerris.Benchmarks -c Release --no-build --)

# Counts. Official values are the planned ones; quick values only prove the steps run end to end.
if [[ "$quick" == 1 ]]; then
  launch_runs=2; launch_settle=2000
  typing_runs=1; typing_keys=20
  idle_settle=1000; idle_window=5000
  shared_cycles=60; shared_every=20; lsp_cycles=40; lsp_every=20
  conc_readers=2; conc_edits=200
  headless_runs=2; headless_settle=2000
  mcp_window=10000
else
  launch_runs=20; launch_settle=5000
  typing_runs=3; typing_keys=200
  idle_settle=10000; idle_window=60000
  shared_cycles=3000; shared_every=250; lsp_cycles=1500; lsp_every=250
  conc_readers=4; conc_edits=5000
  headless_runs=5; headless_settle=5000
  mcp_window=10000
fi
mixed_runs=5; mixed_settle=5000

# Planned steps and their settle/window times. The total is an estimate from these numbers, not a measurement.
# launch 20 x (5 s settle + ~3 s start) + launch-mixed and launch-folder 5 x (5 s + ~3 s) each + idle 10 s settle + 60 s window
# + typing 3 x 200 keys (~1 min each, guess) + engine-cycles 3000 + 1500 cycles at ~0.14 s/cycle (measured on G-308)
# + headless 2 x 5 x (5 s + ~1 s) + mcp-concurrent 10 s window + workspace probe ~1 min + concurrent ~1 min
# + AOT publish of the app and the headless host 3-5 min each (guess) + fixture generation ~1 min if missing.
estimate_min=45
echo "Official run ${run_tag}: estimated total about ${estimate_min} minutes (estimate, not measured). Quick mode: ${quick}."
echo "Machine: ${machine}, ${cores} cores, load1 ${load_now}, limit ${load_max} (cores x 0.25)."
if awk "BEGIN { exit !($load_now >= $load_max) }"; then
  echo "Load ${load_now} is at or above the limit ${load_max}. Stop other work and rerun (or set LOAD_MAX for a quick proof)."
  exit 3
fi
if [[ $dry_run == 1 ]]; then
  echo "Dry run: steps would be build, AOT publish of app and headless, fixtures, launch (G-300/G-302), launch-mixed and"
  echo "launch-folder (G-301), typing (G-303, G-305), workspace (G-306), idle (G-307), engine-cycles shared/lsp (G-308),"
  echo "headless plain and mcp (G-300), mcp-concurrent (G-309), concurrent (G-309 in-process). Nothing ran."
  exit 0
fi

mkdir -p "$work" "$results_dir"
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

# AOT publish of the product and of the headless host. Warnings stay errors: a failure aborts the run.
if ! run_step aot-publish aot-publish ./scripts/dotnet publish src/Gerris.Desktop -c Release -r osx-arm64 -p:PublishAot=true -o "$aot_dir"; then
  echo "AOT publish failed; see $work/aot-publish.err. Aborting: every app step needs the AOT binary."
  exit 4
fi
if ! run_step aot-headless aot-headless ./scripts/dotnet publish src/Gerris.Headless -c Release -r osx-arm64 -p:PublishAot=true -o "$headless_dir"; then
  echo "AOT publish of gerris-headless failed; see $work/aot-headless.err. Aborting: the headless steps need it."
  exit 4
fi
app="$aot_dir/Gerris"

# Fixtures: generated once, reused on later runs. Large file: 100 MiB; tree: 100k files; mixed: web solution with C#, HTML, JS, JSON.
if [[ ! -f "$fx/large-100mib.cs" ]]; then
  run_step fixture-large fixture-large ./scripts/dotnet run --project bench/Gerris.Fixtures -c Release -- generate LargeFile "$fx" || true
fi
if [[ ! -d "$fx/tree100k" ]]; then
  run_step fixture-tree fixture-tree ./scripts/dotnet run --project bench/Gerris.Fixtures -c Release -- generate HundredThousandFileTree "$fx/tree100k" || true
fi
if [[ ! -f "$fx/mixed/src/Web.Mvc/Program.cs" ]]; then
  run_step fixture-mixed fixture-mixed ./scripts/dotnet run --project bench/Gerris.Fixtures -c Release -- generate MixedWebSolution "$fx/mixed" || true
fi
mixed="$(cd "$fx/mixed" 2>/dev/null && pwd)" || { echo "Mixed fixture missing; see $work/fixture-mixed.err"; exit 1; }
mixed_tabs=("src/Web.Mvc/Program.cs" "src/Web.Mvc/wwwroot/index.html" "src/Web.Mvc/wwwroot/js/site.js" "src/Web.Mvc/appsettings.json")
for tab in "${mixed_tabs[@]}"; do
  [[ -f "$mixed/$tab" ]] || { echo "Mixed fixture lacks $tab; the G-301 session would restore nothing."; exit 1; }
done
# G-301 session: the mixed workspace with four tabs of different languages. Keys are PascalCase, as SessionJson writes them.
session_seed="$work/session-mixed.json"
jq -n --arg ws "$mixed" --arg first "${mixed_tabs[0]}" --args '
  ($ARGS.positional) as $tabs |
  {Version: 1, Workspace: $ws, ActiveFile: $first, Tabs: ($tabs | map({RelativePath: ., Anchor: 0, Caret: 0}))}' \
  "${mixed_tabs[@]}" > "$session_seed"

# Sample inputs. Workspaces the headless steps edit are copied fresh before each step.
sample="artifacts/bench/official/sample.cs"
[[ -f "$sample" ]] || { mkdir -p "$(dirname "$sample")"; printf 'class Sample\n{\n    int Value() => 1;\n}\n' > "$sample"; }
lsp_ws="artifacts/bench/official/lsp-ws"
mkdir -p "$lsp_ws"
[[ -f "$lsp_ws/a.demo" ]] || printf 'let x\n' > "$lsp_ws/a.demo"
empty_ws="$work/empty-ws"
mcp_ws="$work/mcp-ws"
fresh_ws() { rm -rf "$mcp_ws"; mkdir -p "$mcp_ws"; cp "$sample" "$mcp_ws/sample.cs"; }
mkdir -p "$empty_ws"

data="$work/data"
mkdir -p "$data"

# G-300 / G-302: empty editor cold start (fresh launches) and footprint.
run_step G-300-302 launch "${B[@]}" launch --data-root "$data/launch" --scenario G-302 --runs "$launch_runs" --settle-ms "$launch_settle" \
  --target-ms 1000 --target-mib 100 --label aot-empty --json "$work/launch.json" -- "$app"
# G-301: mixed-language folder. Session restore opens the four tabs (no folder argument: a folder argument disables restore).
run_step G-301-session launch-mixed "${B[@]}" launch --data-root "$data/launch-mixed" --scenario G-301 --runs "$mixed_runs" \
  --settle-ms "$mixed_settle" --seed-session "$session_seed" --label aot-mixed-session --json "$work/launch-mixed.json" -- "$app"
# G-301 variant: the same folder opened through the folder argument, for comparison.
run_step G-301-folder launch-folder "${B[@]}" launch --data-root "$data/launch-folder" --scenario G-301 --runs "$mixed_runs" \
  --settle-ms "$mixed_settle" --label aot-mixed-folder --json "$work/launch-folder.json" -- "$app" "$mixed"
# G-303 / G-305: keystroke-to-present on a short file and on the 100 MiB file.
run_step G-303 typing-short "${B[@]}" typing --data-root "$data/typing-short" --scenario G-303 --runs "$typing_runs" --keys "$typing_keys" \
  --file "$sample" --target-ms 8 --label typing-short --json "$work/typing-short.json" -- "$app"
run_step G-305 typing-large "${B[@]}" typing --data-root "$data/typing-large" --scenario G-305 --runs "$typing_runs" --keys "$typing_keys" \
  --file "$fx/large-100mib.cs" --target-ms 8 --label typing-large100 --json "$work/typing-large.json" -- "$app"
# G-306: 100k-file workspace (walk, match, content search, root listing) as one-pass JSON.
run_step G-306 workspace "${P[@]}" workspace "$fx/tree100k"
# G-307: idle CPU.
run_step G-307 idle "${B[@]}" idle --data-root "$data/idle" --scenario G-307 --settle-ms "$idle_settle" --window-ms "$idle_window" \
  --target-cpu 0.5 --label aot-empty --json "$work/idle.json" -- "$app"
# G-308: shared-engine cycles and LSP-session cycles, checkpoints every N cycles.
run_step G-308-shared engine-shared "${P[@]}" engine-cycles shared "$sample" "$data/cycles-shared" "$shared_cycles" "$shared_every" 4096
run_step G-308-lsp engine-lsp "${P[@]}" engine-cycles lsp "$lsp_ws/a.demo" "$data/cycles-lsp" "$lsp_cycles" "$lsp_every" 4096
# G-300: headless host footprint, plain (no client) and with an MCP session over stdio (initialize, open, read).
run_step G-300-headless-plain headless-plain "${B[@]}" headless --data-root "$data/headless-plain" --workspace "$empty_ws" --mode plain \
  --runs "$headless_runs" --settle-ms "$headless_settle" --scenario G-300 --label headless-plain --json "$work/headless-plain.json" -- "$headless"
fresh_ws
run_step G-300-headless-mcp headless-mcp "${B[@]}" headless --data-root "$data/headless-mcp" --workspace "$mcp_ws" --mode mcp --file sample.cs \
  --runs "$headless_runs" --settle-ms "$headless_settle" --scenario G-300 --label headless-mcp --json "$work/headless-mcp.json" -- "$headless"
# G-309 over MCP stdio: one headless session, writer (with stale-version edits) and reader for a sustained window.
fresh_ws
run_step G-309-mcp mcp-concurrent "${B[@]}" mcp-concurrent --data-root "$data/mcp-concurrent" --workspace "$mcp_ws" --file sample.cs \
  --duration-ms "$mcp_window" --scenario G-309 --label mcp-stdio --json "$work/mcp-concurrent.json" -- "$headless"
# G-309 in-process: concurrent agent and human edits, readers and edits as configured.
run_step G-309 concurrent "${P[@]}" concurrent "$sample" "$conc_readers" "$conc_edits"

# Aggregate: raw JSON per step plus the table with target and verdict. Missing or invalid JSON is reported as such.
{
  printf '{"run": "%s", "commit": "%s", "quick": %s, "load1Start": %s, "steps": {' "$run_tag" "$(git rev-parse --short HEAD)" "$quick" "$load_now"
  first=1
  for f in launch launch-mixed launch-folder typing-short typing-large workspace idle engine-shared engine-lsp headless-plain headless-mcp mcp-concurrent concurrent; do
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
  [[ "$quick" == 1 ]] && echo && echo "**Quick mode: tiny counts. Not official numbers.**"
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
    ((.steps["launch-mixed"] // {}) as $m |
     if $m.samples then "| G-301 | session restore, 4 tabs in C#/HTML/JS/JSON: first frame median ms / tree footprint median MiB | \(fmt($m.samples.firstFrameMs.median)) / \(fmt($m.samples.treeFootprintMiB.median)) | probe (no target) | \($m.verdict // "n/a") |"
     else "| G-301 | session restore | not measured | probe | fail |" end),
    ((.steps["launch-folder"] // {}) as $m |
     if $m.samples then "| G-301 | folder argument, same folder: first frame median ms / tree footprint median MiB | \(fmt($m.samples.firstFrameMs.median)) / \(fmt($m.samples.treeFootprintMiB.median)) | probe (no target) | \($m.verdict // "n/a") |"
     else "| G-301 | folder argument | not measured | probe | fail |" end),
    ((.steps["typing-short"] // {}) as $t |
     if $t.samples then "| G-303 | keystroke p95 ms (short file) | \(fmt($t.samples.keystrokeMs.p95)) | \($t.target.keystrokeP95Ms) | \($t.verdict // "n/a") |"
     else "| G-303 | keystroke | not measured | 8 ms p95 | fail |" end),
    ((.steps["typing-large"] // {}) as $t |
     if $t.samples then "| G-305 | keystroke p95 ms (100 MiB file) | \(fmt($t.samples.keystrokeMs.p95)) | \($t.target.keystrokeP95Ms) | \($t.verdict // "n/a") |"
     else "| G-305 | keystroke (100 MiB) | not measured | 8 ms p95 | fail |" end),
    ((.steps.idle // {}) as $i |
     if $i.samples then "| G-307 | idle tree CPU % of one core | \(fmt($i.samples.treeCpuPercent)) | \($i.target.cpuPercentOfOneCore) | \($i.verdict // "n/a") |"
     else "| G-307 | idle CPU | not measured | 0.5 % | fail |" end),
    ((.steps["headless-plain"] // {}) as $h |
     if $h.samples then "| G-300 | headless host, plain: footprint median MiB / tree median MiB | \(fmt($h.samples.footprintMiB.median)) / \(fmt($h.samples.treeFootprintMiB.median)) | probe (no target) | \($h.verdict // "n/a") |"
     else "| G-300 | headless plain | not measured | probe | fail |" end),
    ((.steps["headless-mcp"] // {}) as $h |
     if $h.samples then "| G-300 | headless host with MCP session: footprint median MiB / tree median MiB | \(fmt($h.samples.footprintMiB.median)) / \(fmt($h.samples.treeFootprintMiB.median)) | probe (no target) | \($h.verdict // "n/a") |"
     else "| G-300 | headless MCP | not measured | probe | fail |" end),
    (if .steps["engine-shared"] then "| G-308 | shared cycles: footprint first/last MiB | \(.steps["engine-shared"].checkpoints[0].footprintMiB // "n/a" | tostring | .[0:6]) / \(.steps["engine-shared"].checkpoints[-1].footprintMiB // "n/a" | tostring | .[0:6]) | plateau | probe (no verdict) |" else "| G-308 | shared cycles | not measured | plateau | fail |" end),
    (if .steps["engine-lsp"] then "| G-308 | LSP cycles: cycles with child after close | \(.steps["engine-lsp"].cyclesWithChildAfterClose) | 0 | probe (no verdict) |" else "| G-308 | LSP cycles | not measured | 0 | fail |" end),
    ((.steps["mcp-concurrent"] // {}) as $c |
     if $c.samples then "| G-309 (MCP stdio) | edit p95 ms / reader p95 ms | \(fmt($c.samples.edits.p95)) / \(fmt($c.samples.readerQueries.p95)); stale rejected \($c.samples.staleRejected)/\($c.samples.staleAttempts), unexpected \($c.samples.unexpectedErrors), reader errors \($c.samples.readerErrors) | stale versions rejected | probe (no verdict) |"
     else "| G-309 (MCP stdio) | sustained writer and reader | not measured | stale rejected | fail |" end),
    (if .steps.concurrent then "| G-309 | in-process edit p95 ms with readers | see JSON | p95 editing latency; stale versions rejected | probe (no verdict) |" else "| G-309 | concurrent | not measured | p95; stale rejected | fail |" end),
    (if .steps.workspace then "| G-306 | 100k file-name search, walk and match ms | see JSON | no eager content load | probe (no verdict) |" else "| G-306 | 100k workspace | not measured | bounded memory | fail |" end)
  ' "$results_json"
  echo
  echo "Not covered by this script: G-304 (manual scroll), G-310 (regression gate). The G-309 MCP row is one headless session over stdio; in-process concurrency is the separate G-309 row."
  echo
  echo "Probe rows have no harness verdict; their numbers are judged in the task report. \`n/a\` means the step failed or the field is missing; see \`${work}/*.err\`."
} > "$results_md"

echo "Wrote ${results_json} and ${results_md}."
jq -e '[.status[] | select(.exit != 0)] | length == 0' "$results_json" >/dev/null && exit 0 || exit 1
