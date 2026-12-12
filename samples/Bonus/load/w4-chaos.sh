#!/bin/bash
# Chaos: 8 cycles of (withdrawals + transfers, kill -9 at a random moment), the partner flapping, then drain.
cd "$(dirname "$0")"
export PARTNER_FAIL_BEFORE=0.15 PARTNER_FAIL_AFTER=0.15
./fresh.sh
for c in 1 2 3 4 5 6 7 8; do
  ./run.sh w4-c$c run --transfers 200 --concurrency 20 --withdrawals 60 --pace-ms 1000
  if (( RANDOM % 2 == 0 )); then
    down=$(( 10 + RANDOM % 80 )); ( sleep $(( 1 + RANDOM % 4 )); kill -9 $(cat partner.pid); echo "  partner down for ${down}s at $(date +%T)"; sleep $down; ./partner-up.sh; echo "  partner up $(date +%T)" ) &
  fi
  t=$(( 2 + RANDOM % 8 )); sleep $t; kill -9 $(cat worker.pid)
  echo "cycle $c: worker killed after ${t}s at $(date +%T), withdrawals sent: $(grep -c '^WITHDRAWAL' logs/w4-c$c.log)"
  sleep 2
done
wait
pgrep -f Partner.dll >/dev/null || ./partner-up.sh
./run.sh w4-drain serve; echo "drain from $(date +%T)"
for i in $(seq 1 40); do sleep 30; echo "--- $(date +%T)"; ./check-w.sh; done
