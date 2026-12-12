#!/bin/bash
# Partner applies every credit and loses every answer, then goes down for 4 minutes; our worker is killed in between.
cd "$(dirname "$0")"; export PROBE_NO_TAIL=1
pkill -f Partner.dll; sleep 1
PARTNER_FAIL_BEFORE=0 PARTNER_FAIL_AFTER=1.0 ./fresh.sh
./run.sh w6 run --transfers 100 --concurrency 20 --withdrawals 100
sleep 20; pkill -9 -f Partner.dll; echo "partner down $(date +%T)"; ./check-w.sh | head -3
sleep 30; kill -9 $(cat worker.pid); echo "worker killed $(date +%T)"; sleep 3; ./run.sh w6-r serve
sleep 190; PARTNER_FAIL_BEFORE=0 PARTNER_FAIL_AFTER=0 ./partner-up.sh; echo "partner up (healthy) $(date +%T)"
for i in $(seq 1 30); do sleep 20; echo "--- $(date +%T)"; ./check-w.sh | head -4; done
