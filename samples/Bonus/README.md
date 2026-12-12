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
  A refusal is one of the codes the partner's contract lists for that call (`IsRefusal`); anything else is unknown, and
  the step is made again.
- **The message** (`CreditAtThePartner`, `HoldAtThePartner`) is the fast path: it makes the step as soon as the intent
  is committed, with Koto's default retries.
- **The job** (`SettleWithdrawals`, `SettleTopUps`, every 15 seconds) is the guarantee: it reads what waits in the
  database, makes the same step, and applies the deadline. Nothing depends on a message arriving. Once a run it writes
  one `Error` line with the number of operations that have waited past the deadline.

## Tests

`dotnet test samples/Bonus/Bonus.Tests` — no Docker. The service runs on the in-memory storage of Koto.Testing, the
partner is `Bonus.Partner` in the test's process, reached by the worker's real HTTP client. After every answer of the
partner and every step the tests check ours + theirs.

| File | What it pins |
|---|---|
| `TopUpTests.cs` | kind 1 |
| `WithdrawalOfMilesTests.cs` | kind 2 |
| `WithdrawalOfAGiftCardTests.cs` | kind 3 |
| `IsRefusalTests.cs` | every row of the error table of `Koto.Infrastructure.Http`: a refusal or unknown |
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
end differs from it, a key differs between the two sides, or an operation is still waiting — dead letters are counted
and never replayed.

**Dead letters after an outage.** While the partner is down, the messages of the saga's steps (`PartnerCreditRequested`,
`PartnerHoldRequested`) run out of retries and land in the dead letter queue. Do not replay them: the job makes the same
step for everything that still waits.
