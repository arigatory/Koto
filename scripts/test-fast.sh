#!/usr/bin/env bash
# The fast loop: tests that need no Docker (everything not marked [Trait("Category", "Integration")]).
#
#   scripts/test-fast.sh                  the test projects the uncommitted changes can break
#   scripts/test-fast.sh main             the same plus the commits since main
#   scripts/test-fast.sh --all            every test project of Koto.slnx
#   scripts/test-fast.sh tests/X.Tests …  the given test projects (a directory or a .csproj)
#
# Extra arguments after -- go to dotnet test (e.g. -- --filter-free options, --no-build).
# Before a commit run scripts/test-all.sh: the integration tests (Postgres, Kafka) catch what these cannot.
set -euo pipefail
cd "$(dirname "$0")/.."

export KOTO_TESTS_WITHOUT_DOCKER=1   # a Docker test without the trait fails at once instead of starting a container
FILTER='Category!=Integration'

extra=()
args=()
while [[ $# -gt 0 ]]; do
  if [[ "$1" == "--" ]]; then shift; extra=("$@"); break; fi
  args+=("$1"); shift
done

if [[ ${#args[@]} -eq 1 && "${args[0]}" == "--all" ]]; then
  exec dotnet test Koto.slnx --filter "$FILTER" ${extra[@]+"${extra[@]}"}
fi

projects=()
if [[ ${#args[@]} -gt 0 && ( -d "${args[0]}" || "${args[0]}" == *.csproj ) ]]; then
  for a in "${args[@]}"; do
    if [[ -d "$a" ]]; then projects+=("$(ls "$a"/*.csproj | head -1)"); else projects+=("$a"); fi
  done
else
  while IFS= read -r line; do projects+=("$line"); done < <(python3 scripts/affected-tests.py ${args[@]+"${args[@]}"})
fi

if [[ ${#projects[@]} -eq 0 ]]; then
  echo "test-fast: no test project is affected by the changes (scripts/test-fast.sh --all runs every fast test)."
  exit 0
fi

echo "test-fast: ${projects[*]}"
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT
python3 - "$PWD/Koto.slnx" "$dir/affected.slnf" "${projects[@]}" <<'PY'
import json, sys
solution, target, *projects = sys.argv[1:]
json.dump({"solution": {"path": solution, "projects": projects}}, open(target, "w"))
PY
dotnet test "$dir/affected.slnf" --filter "$FILTER" ${extra[@]+"${extra[@]}"}
