#!/bin/bash
cd "$(dirname "$0")"
(ASPNETCORE_URLS=http://localhost:5091 nohup dotnet ../Bonus.Partner/bin/Debug/net10.0/Bonus.Partner.dll >> logs/partner.log 2>&1 & echo $! > partner.pid); sleep 2
