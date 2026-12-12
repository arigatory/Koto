# Bonus — a saga with an outside partner

A loyalty programme: accounts with points, transfers between them, and two operations that need a partner's programme
over HTTP. The partner can be slow, down, or do the work and lose the answer; the points must never exist twice.

| | The partner's effect | Example here | When the deadline passes | Ours changes |
|---|---|---|---|---|
| 1 | a hold: the member cannot spend it, and has gained nothing | `TopUp` — points come from the partner | refused at once; the release is repeated until confirmed | only after the hold is confirmed |
| 2 | a credit the partner can cancel by the key | `Withdrawal` of miles | `Cancelling`; the points come back only after the partner confirmed the cancellation; a rejected cancellation ends as `Credited` | debited at once |
| 3 | a credit the partner cannot cancel | `Withdrawal` of a gift card | nothing is refused: the job asks under the same key until the partner answers, and a person is told | debited at once |

The rule behind the table: **ours + theirs is never above what there was**. Less is fine for a while.

## How it is built

- **The intent** (`WithdrawPointsCommand`, `TopUpPointsCommand`) saves the aggregate in its waiting state and answers at
  once. Its id comes from the client and is the key of every call to the partner; the same request sent again gets the
  same answer.
- **A step** (`Bonus.Worker/Partner/PartnerSteps.cs`) is one call to the partner and the command that records its answer.
  A refusal is a 4xx whose code the partner's contract lists for that call (`IsRefusal`); a success is a 2xx that names
  the key the partner applied. Anything else — a timeout, 5xx and 429 whatever their body, a page of a proxy — is
  unknown, and the step is made again.
- **The message** (`CreditAtThePartner`, `HoldAtThePartner`) is the fast path: it makes the step as soon as the intent
  is committed. When the partner does not answer, the message is discarded (the rule in `Program.cs`): the job makes
  the step, so there is nothing to retry and nothing to keep.
- **The job** (`SettleWithdrawals`, `SettleTopUps`, every 15 seconds) is the guarantee: it reads what waits in the
  database, makes the same step, and applies the deadline. Nothing depends on a message arriving. Once a run it writes
  one `Error` line with the number of operations that have waited past the deadline.
- **A command of the job looks at the state.** Between the job's reading and its command the message may have recorded
  the outcome, so `StartCancelling`, `Expire` and every outcome change nothing when the state has moved on.

## The transfer, under load

A transfer is an aggregate with its id from the client; the handlers of its event change the two accounts, and the
command locks both first (`Bonus.Application/Transfers/TransferPoints.cs`). Measured in a review probe, 2000 transfers
over 20–40 accounts, 50 requests at once: without `LockAsync` 4–5 % gave up with `409 general.aggregate.conflict` at the
default 5 attempts (17 % at 3) and opposite transfers deadlocked; with it no command gave up and there was no deadlock, at
50 and at 200 requests at once. The price is the wait: p95 0.3 s at 50, 0.8 s at 200. `load/transfer-twice.sh` and
`load/transfer-kill.sh` check that a transfer sent twice, or again after `kill -9`, happens once.

## Tests

`dotnet test samples/Bonus/Bonus.Tests`. All but one class need no Docker (`scripts/test-fast.sh` runs exactly those):
the service runs on the in-memory storage of Koto.Testing, the partner is `Bonus.Partner` in the test's process, reached
by the worker's real HTTP client. After every answer of the partner and every step the tests check ours + theirs.
`WaitingInPostgresTests` (trait `Integration`) needs Docker: it runs the job's queries in a real PostgreSQL.

| File | What it pins |
|---|---|
| `TopUpTests.cs` | kind 1 |
| `WithdrawalOfMilesTests.cs` | kind 2 |
| `WithdrawalOfAGiftCardTests.cs` | kind 3 |
| `IsRefusalTests.cs` | every row of the error table of `Koto.Infrastructure.Http`, 5xx and 429 with the partner's code, every kind of 2xx: a refusal, a success or unknown |
| `WaitingInPostgresTests.cs` | the job finds exactly what waits, page by page, and counts the overdue — in PostgreSQL |
| `FakePartnerTests.cs` | what the saga needs from the partner's contract |
| `WithdrawalTests.cs`, `ScenarioTests.cs` | the aggregate and the commands alone |

## Acceptance under failures

Needs Docker (Postgres for the worker). The partner runs as its own process and keeps its state while the worker is
killed with `-9`.

```bash
samples/Bonus/load/w5.sh [withdrawals=100] [outage seconds=240]   # miles: the cancellation after the deadline
samples/Bonus/load/w6.sh [withdrawals=100] [outage seconds=240]   # miles, gift cards and top-ups at once
```

The partner does the work and loses every answer, then is down for longer than the deadline (2 minutes) and than the
retries of a message; the worker is killed during the outage and started again. Every 3 seconds a snapshot goes to
`snapshots.log`: ours, theirs, sum. The script exits with a non-zero code when a snapshot is above the initial sum, the
end differs from it, a key differs between the two sides, an operation is still waiting, or a dead letter is left.

**No dead letters after an outage.** A consumer of a step the partner did not answer throws
`PartnerDidNotAnswerException`, and the service has a rule for it in `Program.cs`:
`opts.Policies.OnException<PartnerDidNotAnswerException>().Discard();`. The message is neither retried nor kept: the
job makes the same step for everything that still waits. It costs one `Error` line (2014) a message, not one an
attempt, and the dead letter queue stays what it is for — a sign of a real failure: any other exception of a consumer
still goes through Koto's retries and ends there. Without the rule the saga is just as correct: the messages of the
steps die during the outage and need no replay (`DEAD_LETTERS=any load/w6.sh` accepts such a run).
