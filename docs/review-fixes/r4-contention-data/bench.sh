#!/bin/bash
# bench.sh <variant> <maxAttempts> <seed> <parallel> [lockTimeoutMs] [lock]
P=/private/tmp/claude-501/s/610549585181/scratchpad/probe; cd $P
V=$1; M=$2; SEED=$3; PAR=$4; LT=${5:-}; LK=${6:-0}; N=40; T=$V-m$M-s$SEED-p$PAR
L() { dotnet Transfer.Load/bin/Release/net10.0/Transfer.Load.dll "$@"; }
[ -f api.pid ] && kill $(cat api.pid) 2>/dev/null; sleep 1
docker exec rv4c-pg psql -U postgres -q -c 'drop database if exists points with (force)' -c 'create database points'
ConnectionStrings__Points="Host=localhost;Port=55461;Database=points;Username=postgres;Password=postgres;Maximum Pool Size=100" \
 MaxAttempts=$M KOTO_PROTO_LOCK_TIMEOUT_MS=$LT PROBE_LOCK=$LK ASPNETCORE_ENVIRONMENT=Production ASPNETCORE_URLS=http://localhost:5761 Logging__LogLevel__Default=Warning \
 nohup dotnet Transfer.Api/bin/Release/net10.0/Transfer.Api.dll > runs/api-$T.log 2>&1 &
echo $! > api.pid
for i in $(seq 1 120); do curl -sf http://localhost:5761/probe/stats >/dev/null && break; sleep 0.5; done
D0=$(docker logs rv4c-pg 2>&1 | grep -c "deadlock detected"); T0=$(docker logs rv4c-pg 2>&1 | grep -c "lock timeout")
L setup http://localhost:5761 $N 100 $((N/5)) runs/state-$T.json >/dev/null
L run http://localhost:5761 runs/state-$T.json 2000 $PAR $SEED runs/run-$T.jsonl > runs/send-$T.out
sleep 3
L verify http://localhost:5761 runs/state-$T.json runs/run-$T.jsonl > runs/verify-$T.out
curl -s http://localhost:5761/probe/stats > runs/stats-$T.json
D=$(( $(docker logs rv4c-pg 2>&1 | grep -c 'deadlock detected') - D0 )); LTO=$(( $(docker logs rv4c-pg 2>&1 | grep -c 'lock timeout') - T0 ))
python3 summarize.py "$T" "$V" "$M" "$SEED" "$PAR" "$D" "$LTO" >> results.tsv
tail -1 results.tsv
