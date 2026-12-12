# Shared by the transfer acceptance scripts. BONUS_DB set: use that database (it is recreated!); otherwise a
# Postgres container of the script's own, removed on exit.
cd "$(dirname "${BASH_SOURCE[0]}")/.."
logs=$(mktemp -d "${TMPDIR:-/tmp}/bonus-transfer.XXXXXX")
container=""
worker=""
cleanup() {
  if [ -n "$worker" ]; then kill -9 "$worker" 2>/dev/null; fi
  if [ -n "$container" ]; then docker rm -f "$container" >/dev/null; fi
  echo "logs: $logs"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }

# A longer series would be refused for a lack of points (TransferAcceptance).
{ [ "$count" -ge 1 ] && [ "$count" -le 6000 ]; } 2>/dev/null || fail "count must be from 1 to 6000, got '$count'"

dotnet build Bonus.Worker -v q >"$logs/build.log" 2>&1 || fail "build, see $logs/build.log"

if [ -z "$BONUS_DB" ]; then
  container="bonus-transfer-$$"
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
fi

export KOTO_LOG_LEVEL=${KOTO_LOG_LEVEL:-Warning}
dll=Bonus.Worker/bin/Debug/net10.0/Bonus.Worker.dll
dotnet "$dll" setup >"$logs/setup.log" 2>&1 || fail "setup, see $logs/setup.log"
grep -q '^SETUP-DONE' "$logs/setup.log" || fail "setup, see $logs/setup.log"
grep -q '^OPEN ' "$logs/setup.log" && fail "accounts not opened, see $logs/setup.log"

# series <log> <args...> — the client in the foreground; its exit code is the verdict.
series() {
  local log=$1; shift
  dotnet "$dll" transfer "$@" >"$logs/$log.log" 2>&1
  local code=$?
  grep -E '^(BEFORE|MISMATCH|OVERLAPPED|SERIES-DONE)' "$logs/$log.log"
  grep -q '^SERIES-DONE' "$logs/$log.log" || fail "the series did not finish, see $logs/$log.log"
  [ $code -eq 0 ] || fail "differences, see $logs/$log.log"
}
