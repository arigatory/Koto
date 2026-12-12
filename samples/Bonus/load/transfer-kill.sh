#!/bin/bash
# kill -9 in the middle of a series of transfers, then the client repeats every id with the same data: every answer a
# success, one transfer per id, the sum of balances unchanged. usage: transfer-kill.sh [count, up to 6000] [kill after N answers]
count=${1:-2000}
after=${2:-$((count / 4))}
source "$(dirname "$0")/transfer-common.sh"

dotnet "$dll" transfer --count "$count" >"$logs/first.log" 2>&1 &
worker=$!
reached=""
deadline=$((SECONDS + 180))   # generous: a busy machine starts the worker slowly
while [ $SECONDS -lt $deadline ]; do
  answered=$(grep '^PROGRESS' "$logs/first.log" | tail -1 | cut -d' ' -f2)
  if [ "${answered:-0}" -ge "$after" ]; then reached=yes; break; fi
  kill -0 $worker 2>/dev/null || break
  sleep 0.02
done
kill -9 $worker 2>/dev/null
wait $worker 2>/dev/null
worker=""
[ -n "$reached" ] || fail "the series never reached $after answers, see $logs/first.log"
grep -q '^SERIES-DONE' "$logs/first.log" && fail "the series finished before the kill: raise the count"

series repeat --count "$count"
before=$(grep '^BEFORE' "$logs/repeat.log" | cut -d' ' -f2)
[ "$before" -gt 0 ] && [ "$before" -lt "$count" ] || fail "the kill was not in the middle: $before of $count were done"
echo "OK: killed after $before of $count transfers, all $count repeated and answered, each made once"
