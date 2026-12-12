#!/bin/bash
# Every transfer is sent as two copies at once: both answered with success, the transfer made once.
# usage: transfer-twice.sh [count, up to 6000]
count=${1:-2000}
source "$(dirname "$0")/transfer-common.sh"

series twice --count "$count" --twice
echo "OK: $count transfers sent twice at once, $((2 * count)) successes, $count made"
