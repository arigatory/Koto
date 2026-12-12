#!/bin/bash
# The acceptance of the saga with a partner: the partner does the work and loses every answer, then is down for longer
# than the deadline and than the retries of a message; the worker is killed with -9 during the outage and started again.
# Passed: no snapshot with ours + theirs above what there was, equality at the end, every key agrees on both sides,
# and no dead letter: a step the partner did not answer is discarded, the job makes it.
#
# usage: saga-outage.sh <miles|gift-card|mixed> [withdrawals] [outage seconds]      (see w5.sh, w6.sh)
#   TOP_UPS=n   top-ups to send (default: half of the withdrawals)     KILL=0      do not kill the worker
#   LOSING=s    seconds of lost answers before the outage (20)         SETTLE=s    wait this long for the end (300)
#   DEAD_LETTERS=any   do not require zero dead letters: a run on Koto's default retry policy (the rule in Program.cs
#                      taken out), where the messages of the steps die during the outage and nothing is replayed
reward=${1:?usage: saga-outage.sh <miles|gift-card|mixed> [withdrawals] [outage seconds]}
withdrawals=${2:-100}
outage=${3:-240}
top_ups=${TOP_UPS:-$((withdrawals / 2))}

cd "$(dirname "$0")/.."
logs=$(mktemp -d "${TMPDIR:-/tmp}/bonus-saga.XXXXXX")
container="" worker="" partner="" watcher=""
cleanup() {
  for pid in $watcher $worker $partner; do kill -9 "$pid" 2>/dev/null; wait "$pid" 2>/dev/null; done
  if [ -n "$container" ]; then docker rm -f "$container" >/dev/null; fi
  echo "logs: $logs"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
say() { echo "$(date +%T) $*" | tee -a "$logs/snapshots.log"; }

dotnet build Bonus.Worker -v q >"$logs/build.log" 2>&1 && dotnet build Bonus.Partner -v q >>"$logs/build.log" 2>&1 \
  || fail "build, see $logs/build.log"

# ── Postgres for the worker, in a container of the script's own ──
container="bonus-saga-$$"
docker run -d --name "$container" -e POSTGRES_PASSWORD=pg -e POSTGRES_DB=bonus -p 127.0.0.1::5432 \
  postgres:17-alpine -c max_connections=200 >/dev/null || fail "docker run"
ready=""
for _ in $(seq 1 60); do
  # -h 127.0.0.1: the temporary server of the first start listens on the socket only.
  if docker exec "$container" pg_isready -h 127.0.0.1 -U postgres -d bonus >/dev/null 2>&1; then ready=yes; break; fi
  sleep 1
done
[ -n "$ready" ] || fail "postgres did not start"
port=$(docker port "$container" 5432/tcp | head -1 | sed 's/.*://')
export BONUS_DB="Host=127.0.0.1;Port=$port;Database=bonus;Username=postgres;Password=pg;Maximum Pool Size=100"
export KOTO_LOG_LEVEL=${KOTO_LOG_LEVEL:-Warning}
sql() { docker exec "$container" psql -U postgres -d bonus -At -F'|' -c "$1"; }

# ── The partner: its own process, it keeps its memory while the worker is killed ──
partner_port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
export PARTNER_URL="http://127.0.0.1:$partner_port"
ASPNETCORE_URLS=$PARTNER_URL dotnet Bonus.Partner/bin/Debug/net10.0/Bonus.Partner.dll >"$logs/partner.log" 2>&1 &
partner=$!
for _ in $(seq 1 30); do curl -sf "$PARTNER_URL/state" >/dev/null && break; sleep 0.5; done
curl -sf "$PARTNER_URL/state" >/dev/null || fail "the partner did not start, see $logs/partner.log"
faults() { curl -sf -X POST "$PARTNER_URL/faults" -H 'Content-Type: application/json' -d "$1" || fail "the partner does not take faults"; }

# ── Accounts here, members there ──
dll=Bonus.Worker/bin/Debug/net10.0/Bonus.Worker.dll
dotnet "$dll" setup >"$logs/setup.log" 2>&1 || fail "setup, see $logs/setup.log"
grep -q '^SETUP-DONE' "$logs/setup.log" || fail "setup, see $logs/setup.log"
for id in $(sql 'select "Id" from "Accounts"'); do
  curl -sf -X POST "$PARTNER_URL/members" -H 'Content-Type: application/json' -d "{\"id\":\"$id\",\"points\":1000}" || fail "enrol $id"
done
initial=$(python3 load/saga-check.py total "$PARTNER_URL" "$(sql 'select sum("Balance") from "Accounts"')")
say "there are $initial points: ours + theirs"

# ── Snapshots every 3 seconds: ours, theirs, sum ──
(while true; do
   line=$(python3 load/saga-check.py snapshot "$PARTNER_URL" "$container" 2>>"$logs/snapshot-errors.log") && echo "$(date +%T) $line" >>"$logs/snapshots.log"
   sleep 3
 done) &
watcher=$!

# ── The scenario ──
faults '{"loseAnswer":1}'
say "the partner does the work and loses every answer; $withdrawals withdrawals ($reward) and $top_ups top-ups are sent"
dotnet "$dll" run --withdrawals "$withdrawals" --top-ups "$top_ups" --reward "$reward" >"$logs/worker-1.log" 2>&1 &
worker=$!
sleep "${LOSING:-20}"
grep -q '^INTENTS-SENT' "$logs/worker-1.log" || fail "the intents were not sent in time, see $logs/worker-1.log"
grep -q '^REFUSED' "$logs/worker-1.log" && fail "an intent was refused, see $logs/worker-1.log"

faults '{"down":true}'
say "the partner is down for $outage s"
down_at=$SECONDS
if [ "${KILL:-1}" = 1 ]; then
  sleep $((outage / 8))
  kill -9 $worker; wait $worker 2>/dev/null
  say "the worker is killed with -9"
  sleep 3
  dotnet "$dll" serve >"$logs/worker-2.log" 2>&1 &
  worker=$!
  say "the worker is started again"
fi
sleep $((outage - (SECONDS - down_at)))

faults '{}'
say "the partner is back and healthy"
waiting='select (select count(*) from "Withdrawals" where "Status" in ('"'AwaitingPartner','Cancelling'"'))
              + (select count(*) from "TopUps" where "Status" = '"'AwaitingHold'"' or "ReleasePending")'
left=""
for _ in $(seq 1 $(( ${SETTLE:-300} / 3 ))); do
  left=$(sql "$waiting")
  [ "$left" = 0 ] && break
  sleep 3
done
sleep 4   # one more snapshot after the end
kill $watcher 2>/dev/null; wait $watcher 2>/dev/null; watcher=""
say "the end: $left waiting"

# ── The verdict ──
sql 'select '"'withdrawal-'"' || "Id", "Status" from "Withdrawals"' >"$logs/ours.txt"
sql 'select '"'top-up-'"' || "Id", case when "ReleasePending" then '"'ReleasePending'"' else "Status" end from "TopUps"' >>"$logs/ours.txt"
dead=$(sql 'select count(*) from wolverine.wolverine_dead_letters' 2>/dev/null || echo "?")
echo "dead letters: $dead, none replayed"
python3 load/saga-check.py verdict "$PARTNER_URL" "$logs" "$initial" "$(sql 'select sum("Balance") from "Accounts"')" "$dead"
