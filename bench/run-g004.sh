#!/usr/bin/env bash
# G-004: start-up, footprint and idle CPU of the minimal Avalonia prototype (macOS ARM64).
# Usage: bench/run-g004.sh <output.md>
set -euo pipefail
cd "$(dirname "$0")/.."
out="$1"
B=(./scripts/dotnet bench/Gerris.Bench/bin/Release/net10.0/Gerris.Bench.dll)
JIT=prototypes/Gerris.Proto.Desktop/bin/Release/net10.0/Gerris.Proto.Desktop
R2R=artifacts/proto/r2r/Gerris.Proto.Desktop
AOT=artifacts/proto/aot/Gerris.Proto.Desktop
mkdir -p "$(dirname "$out")" artifacts/bench
{
  echo "# G-004 raw results ($(date '+%Y-%m-%d %H:%M %Z'), commit $(git rev-parse --short HEAD))"
  echo
  for f in "$JIT" "$R2R" "$AOT"; do echo "- \`$f\`: $(file -b "$f")"; done
  echo
  for variant in "jit-fluent:$JIT:" "jit-simple:$JIT:--theme=simple" "r2r-fluent:$R2R:" "aot-fluent:$AOT:" "aot-simple:$AOT:--theme=simple"; do
    IFS=: read -r label exe arg <<<"$variant"
    echo "## $label"
    echo
    echo '```text'
    "${B[@]}" launch --runs 20 --settle-ms 5000 --label "$label" --json "artifacts/bench/g004-$label.json" -- "$exe" ${arg:+"$arg"}
    echo '```'
    echo
  done
  for variant in "jit-fluent:$JIT" "aot-fluent:$AOT"; do
    IFS=: read -r label exe <<<"$variant"
    echo "## idle CPU $label"
    echo
    echo '```text'
    "${B[@]}" idle --settle-ms 10000 --window-ms 60000 --label "$label" -- "$exe"
    echo '```'
    echo
  done
  echo "## footprint(1) cross-check (aot-fluent, single launch, 6 s settle)"
  echo
  echo '```text'
  "$AOT" --exit-after-ms=15000 >/dev/null & pid=$!
  sleep 6
  /usr/bin/footprint -p "$pid" 2>&1 | grep -iE "phys_footprint|Footprint:|TOTAL" | head -5
  wait "$pid" || true
  echo '```'
} >"$out" 2>&1
