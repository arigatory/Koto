#!/bin/bash
# usage: run.sh <logname> <args...>   — starts the worker in the background, pid in worker.pid
cd "$(dirname "$0")"
name=$1; shift
KOTO_LOG_LEVEL=${KOTO_LOG_LEVEL:-Warning} nohup dotnet ../Bonus.Worker/bin/Debug/net10.0/Bonus.Worker.dll "$@" > logs/$name.log 2>&1 &
echo $! > worker.pid
