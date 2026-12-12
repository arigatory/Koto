#!/usr/bin/env python3
"""The reading side of saga-outage.sh: the total, a snapshot, the verdict."""
import json
import os
import subprocess
import sys
import urllib.request


def partner(url):
    with urllib.request.urlopen(url + "/state", timeout=5) as answer:
        return json.load(answer)


def ours(container):
    sql = 'select sum("Balance") from "Accounts"'
    out = subprocess.run(["docker", "exec", container, "psql", "-U", "postgres", "-d", "bonus", "-At", "-c", sql],
                         capture_output=True, text=True, check=True).stdout
    return int(out.strip())


def snapshot(url, container):
    # Ours is read between two readings of the partner. The partner counts its requests: the same count on both
    # sides means it stood still, so the three numbers are of one moment.
    for _ in range(20):
        before = partner(url)
        balance = ours(container)
        after = partner(url)
        if before["requests"] == after["requests"]:
            theirs = after["spendable"]
            print(f"ours={balance} theirs={theirs} sum={balance + theirs}")
            return 0
    return 1   # too busy for a snapshot of one moment: the next one


def verdict(url, logs, initial, balance, dead):
    state = partner(url)
    problems = []

    # A step the partner did not answer is discarded (Program.cs): an outage leaves no dead letters, so one that is
    # there is a real failure. DEAD_LETTERS=any lifts the requirement, for a run on the default retry policy.
    if dead != "0" and os.environ.get("DEAD_LETTERS") != "any":
        problems.append(f"{dead} dead letters: the outage of the partner must leave none (DEAD_LETTERS=any lifts this)")

    sums = []
    for line in open(f"{logs}/snapshots.log"):
        if " sum=" in line:
            sums.append((int(line.rsplit("sum=", 1)[1]), line.strip()))
    if len(sums) < 3:
        problems.append(f"only {len(sums)} snapshots were taken")
    above = [line for total, line in sums if total > initial]
    if above:
        problems.append(f"{len(above)} snapshots above {initial}, the first: {above[0]}")

    end = balance + state["spendable"]
    if end != initial:
        problems.append(f"the end is ours {balance} + theirs {state['spendable']} = {end}, there were {initial}")

    # Every key agrees: what we call credited the partner holds, what we call refused it does not.
    theirs = {**state["credits"], **state["holds"]}
    agrees = {"Credited": ("credited", "held"), "Refused": (None, "refused", "cancelled", "released")}
    mine = dict(line.strip().split("|") for line in open(f"{logs}/ours.txt") if line.strip())
    waiting = [key for key, status in mine.items() if status not in agrees]
    if waiting:
        problems.append(f"{len(waiting)} still wait for the partner, e.g. {waiting[0]} is {mine[waiting[0]]}: "
                        "the jobs did not bring them to an end")
    differ = [(key, status, theirs.get(key)) for key, status in mine.items()
              if status in agrees and theirs.get(key) not in agrees[status]]
    if differ:
        problems.append(f"{len(differ)} keys differ, e.g. {differ[0][0]}: ours {differ[0][1]}, theirs {differ[0][2]}")
    unknown = [key for key in theirs if key not in mine]
    if unknown:
        problems.append(f"{len(unknown)} keys at the partner are unknown to us, e.g. {unknown[0]}")

    by_status = {}
    for status in mine.values():
        by_status[status] = by_status.get(status, 0) + 1
    print(f"snapshots: {len(sums)}, the highest sum {max((s for s, _ in sums), default=0)} of {initial}; "
          f"the end: ours {balance} + theirs {state['spendable']} = {end}; "
          + ", ".join(f"{status}={count}" for status, count in sorted(by_status.items())))
    for problem in problems:
        print("FAIL:", problem, file=sys.stderr)
    print("OK" if not problems else "FAILED")
    return 1 if problems else 0


if __name__ == "__main__":
    mode, url = sys.argv[1], sys.argv[2]
    if mode == "total":
        print(int(sys.argv[3]) + partner(url)["spendable"])
    elif mode == "snapshot":
        sys.exit(snapshot(url, sys.argv[3]))
    elif mode == "verdict":
        sys.exit(verdict(url, sys.argv[3], int(sys.argv[4]), int(sys.argv[5]), sys.argv[6]))
