#!/usr/bin/env bash
# Runs a task's targeted MSTest filter, then the full regression suite, and appends the
# observed results to docs/evidence/<task>.md. Exit code is nonzero if either run fails.
#   usage: scripts/verify-task.sh G-NNN "<dotnet test --filter expression>" [extra dotnet test args...]
set -uo pipefail
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO"
task="$1"; filter="$2"; shift 2
evidence="docs/evidence/$task.md"
mkdir -p docs/evidence
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

./scripts/dotnet build Gerris.slnx -c Release -nologo -v quiet >"$tmp/build.log" 2>&1
build=$?
if [ $build -ne 0 ]; then
  grep -E "error|warning" "$tmp/build.log" | sort -u | head -40
  echo "BUILD FAILED"; exit 1
fi

./scripts/dotnet test Gerris.slnx --no-build -c Release --filter "$filter" --logger "console;verbosity=normal" "$@" >"$tmp/targeted.log" 2>&1
targeted=$?
./scripts/dotnet test Gerris.slnx --no-build -c Release "$@" >"$tmp/full.log" 2>&1
full=$?

summarize() { grep -E "^\s*(Passed|Failed|Skipped) [A-Za-z_]|(Passed|Failed)! +- |Total tests|error|No test matches" "$1" | sed -E 's/^\s+//' ; }

{
  echo
  echo "### Verification run $(date '+%Y-%m-%d %H:%M:%S %Z') ($(uname -sm), .NET $(./scripts/dotnet --version))"
  echo
  echo "\`\`\`text"
  echo "\$ dotnet test Gerris.slnx --filter \"$filter\"   (exit $targeted)"
  summarize "$tmp/targeted.log"
  echo
  echo "\$ dotnet test Gerris.slnx   (full regression suite, exit $full)"
  summarize "$tmp/full.log" | grep -E "(Passed|Failed)! +- |Failed [A-Za-z_]|error"
  echo "\`\`\`"
} >>"$evidence"

tail -n +1 "$evidence" | sed -n '/### Verification run/,$p' | tail -60
[ $targeted -eq 0 ] && [ $full -eq 0 ]
