#!/bin/bash
# W6: the same outage with all three kinds at once — miles (cancelled after the deadline), gift cards (asked until the
# partner answers) and top-ups (refused at the deadline, the hold released). A message whose step the partner did not
# answer is discarded: the jobs bring every operation to its end, and the outage leaves no dead letters.
# usage: w6.sh [withdrawals=100] [outage seconds=240]
exec "$(dirname "$0")/saga-outage.sh" mixed "${1:-100}" "${2:-240}"
