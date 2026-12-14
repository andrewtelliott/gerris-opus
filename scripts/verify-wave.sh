#!/usr/bin/env bash
# Verifies the tasks of one integration step: builds once, runs the full regression suite once, runs each
# task's targeted MSTest filter, and appends the observed results to docs/evidence/<task>.md.
# Exit code is nonzero if the build, the full suite, or any targeted run fails.
#   usage: scripts/verify-wave.sh G-NNN [G-NNN=<filter> ...]
# Without "=<filter>", the last line of the form  Targeted filter: `<expression>`  (or  Re-verification filter: `...`)
# in the evidence file is used.
set -uo pipefail
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

if ! ./scripts/dotnet build Gerris.slnx -c Release -nologo -v quiet >"$tmp/build.log" 2>&1; then
  grep -E "error|warning" "$tmp/build.log" | sort -u | head -80
  echo "BUILD FAILED"; exit 1
fi

summarize() { grep -E "^\s*(Passed|Failed|Skipped) [A-Za-z_]|(Passed|Failed)! +- |Total tests|error|No test matches" "$1" | sed -E 's/^\s+//' ; }

./scripts/dotnet test Gerris.slnx --no-build -c Release >"$tmp/full.log" 2>&1
full=$?
fullsum="$(summarize "$tmp/full.log" | grep -E "(Passed|Failed)! +- |Failed [A-Za-z_]|error")"
status=$full
stamp="$(date '+%Y-%m-%d %H:%M:%S %Z') ($(uname -sm), .NET $(./scripts/dotnet --version), commit $(git rev-parse --short HEAD))"

for arg in "$@"; do
  task="${arg%%=*}"
  evidence="docs/evidence/$task.md"
  if [ "$arg" != "$task" ]; then
    filter="${arg#*=}"
  else
    filter="$(grep -oE '(Targeted|Re-verification) filter: `[^`]+`' "$evidence" 2>/dev/null | tail -1 | sed -E 's/^[A-Za-z-]+ filter: `(.*)`$/\1/')"
  fi
  if [ -z "$filter" ]; then
    echo "$task: NO TARGETED FILTER (add 'Targeted filter: \`...\`' to $evidence or pass $task=<filter>)"; status=1; continue
  fi
  ./scripts/dotnet test Gerris.slnx --no-build -c Release --filter "$filter" --logger "console;verbosity=normal" >"$tmp/$task.log" 2>&1
  targeted=$?
  [ $targeted -ne 0 ] && status=1
  {
    echo
    echo "### Verification run $stamp"
    echo
    echo '```text'
    echo "\$ dotnet test Gerris.slnx --filter \"$filter\"   (exit $targeted)"
    summarize "$tmp/$task.log"
    echo
    echo "\$ dotnet test Gerris.slnx   (full regression suite, exit $full)"
    echo "$fullsum"
    echo '```'
  } >>"$evidence"
  printf '%s targeted exit %s: %s\n' "$task" "$targeted" "$(grep -hE 'Total tests:|No test matches' "$tmp/$task.log" | tr -s ' ' | tr '\n' ' ')"
  [ $targeted -ne 0 ] && grep -E "^\s*Failed [A-Za-z_]" "$tmp/$task.log" | sed 's/^/    /' | head -10
done

echo "full suite exit $full:"
echo "$fullsum"
exit $status
