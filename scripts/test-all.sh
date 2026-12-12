#!/usr/bin/env bash
# The full run, as CI does it: every test of Koto.slnx, the integration tests on Postgres and Kafka included
# (Docker must be running). Run it before a commit; scripts/test-fast.sh is the loop while working.
#
#   scripts/test-all.sh                   build and test Koto.slnx
#   scripts/test-all.sh -- <args>         extra arguments for dotnet test
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "${1:-}" == "--" ]] && shift
dotnet build Koto.slnx
dotnet test Koto.slnx --no-build "$@"
