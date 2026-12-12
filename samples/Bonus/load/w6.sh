#!/bin/bash
# W6: the same outage with all three kinds at once — miles (cancelled after the deadline), gift cards (asked until the
# partner answers) and top-ups (refused at the deadline, the hold released). The messages keep Koto's default retry
# policy and die during the outage; nothing is replayed: the jobs bring every operation to its end.
# usage: w6.sh [withdrawals=100] [outage seconds=240]
exec "$(dirname "$0")/saga-outage.sh" mixed "${1:-100}" "${2:-240}"
