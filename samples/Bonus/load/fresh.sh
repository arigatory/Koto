#!/bin/bash
cd "$(dirname "$0")"
KOTO_LOG_LEVEL=Warning dotnet ../Bonus.Worker/bin/Debug/net10.0/Bonus.Worker.dll setup > logs/setup-fresh.log 2>&1
kill -9 $(cat partner.pid) 2>/dev/null; sleep 1
DB=postgres ./q.sh 'drop database if exists partner' >/dev/null 2>&1
./partner-up.sh
