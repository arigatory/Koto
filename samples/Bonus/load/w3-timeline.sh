#!/bin/bash
cd "$(dirname "$0")"
sleep 135; kill -9 $(cat worker.pid); echo "worker killed again $(date +%T)"; ./check-w.sh
sleep 3; ./run.sh w3-r2 serve; echo "worker up $(date +%T)"
sleep 160; ./partner-up.sh; echo "partner up $(date +%T)"
for i in $(seq 1 30); do sleep 30; echo "--- $(date +%T)"; ./check-w.sh | head -4; done
