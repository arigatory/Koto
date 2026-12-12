#!/bin/bash
# W5: miles — a credit the partner can cancel. The partner credits and loses every answer, then is down past the
# deadline; the worker is killed with -9 meanwhile. The points come back only after the partner confirmed the
# cancellation, so ours + theirs is never above what there was.
# usage: w5.sh [withdrawals=100] [outage seconds=240]
exec "$(dirname "$0")/saga-outage.sh" miles "${1:-100}" "${2:-240}"
