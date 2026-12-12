# Domain map

Generated from the code by `DomainMap` (Koto.Testing). Do not edit it: change the code and run the tests.

What an operation refuses with and raises, and what a use case may answer, is read from the compiled code; calls through an interface (a repository, a service) are not followed. HTTP is the status Koto's API answers by default (`KotoApiOptions`), read from the code alone: a field does not change it. A command first answers its binding: a field it must carry and left out (a field bound from the route answers in the route instead). `endpoint` is the endpoint of the command: its check before the command and its answer to an outcome (a Minimal API or MVC answer is read when it is a method or a lambda of a class).

## Aggregates

### Account

A member's bonus account: the points they hold.

Operations:

- `Open(AccountId id, Points welcomePoints)` → `Account`
- `Send(Points points)` → `Result`
  - refuses: `FrozenAccountCannotSend`, `NotEnoughPoints`
- `Receive(Points points)` → `Result`
  - refuses: `FrozenAccountCannotReceive`
- `TakeBack(Points points)` → `void` — Points of a withdrawal the partner never credited come back, to a frozen account too.
- `Accept(Points points)` → `void` — Points the partner set aside for a top-up arrive, to an account frozen meanwhile too.
- `Freeze()` → `Result`
  - refuses: `AccountAlreadyFrozen`
- `Unfreeze()` → `Result`
  - refuses: `AccountNotFrozen`

### TopUp

Points that come to the account from the member's balance at the partner. The partner only sets them aside (a hold): the member gets them here once the hold is confirmed, and not before. Its id comes from the client and is the key of every call to the partner.

Rules in numbers:

- `PartnerDeadline` = 2 minutes — A top-up waits this long for the partner's answer.
- `DeadlinePassed` = bonus.top-up.deadline-passed — The reason of a top-up the partner did not answer in time.
- `WaitsForThePartner` = topUp => ((Convert(topUp.Status, Int32) == 0) OrElse topUp.ReleasePending) — What still waits for the partner. The job reads exactly these, so a state left out here would wait for ever.

Operations:

- `DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now)` → `bool`
- `Request(TopUpId id, Account account, Points points, DateTimeOffset now)` → `Result<TopUp>`
  - refuses: `FrozenAccountCannotReceive`
  - raises: `TopUpRequestedDomainEvent`
- `AcceptRepeat(AccountId accountId, int points)` → `Result` — The same request again is fine: it was already taken. The same id for another request is refused.
  - refuses: `TopUpAlreadyRequestedDifferently`
- `ConfirmHold()` → `Result` — The partner holds the points: they arrive here. A hold that comes after the refusal is released.
  - raises: `TopUpCreditedDomainEvent`
- `Expire()` → `Result` — The deadline refuses at once: a hold gave the member nothing, so a hold released late is points that waited, never points twice. The partner may hold them all the same (the answer was lost): the release is pending.
- `ConfirmRelease()` → `Result` — The partner confirmed the release: it holds nothing under this key.
- `Refuse(string reason)` → `Result` — The partner refused with a code of its own: it holds nothing under this key and never will.

### Transfer

Points moved from one account to another. Its id comes from the client, so a repeat is recognised.

Operations:

- `Make(TransferId id, AccountId from, AccountId to, Points points, DateTimeOffset now)` → `Result<Transfer>`
  - refuses: `TransferToTheSameAccount`
  - raises: `TransferMadeDomainEvent`
- `AcceptRepeat(AccountId from, AccountId to, int points)` → `Result` — The same request again is fine: it was already done. The same id for another request is refused.
  - refuses: `TransferAlreadyMadeDifferently`

### TransferNotice

What the subscriber heard about a transfer: one notice per message it handled.

Operations:

- `Hear(Guid transferId, Guid eventId, DateTimeOffset now)` → `TransferNotice`

### Withdrawal

Points that leave the account for the partner's programme. Its id comes from the client and is the key of every call to the partner. What the partner may already have given the member comes back only after it confirmed the cancellation.

Rules in numbers:

- `PartnerDeadline` = 2 minutes — A withdrawal waits this long for the partner's answer.
- `DeadlinePassed` = bonus.withdrawal.deadline-passed — The reason of a withdrawal the partner cancelled after the deadline.
- `WaitsForThePartner` = withdrawal => ((Convert(withdrawal.Status, Int32) == 0) OrElse (Convert(withdrawal.Status, Int32) == 1)) — What still waits for the partner. The job reads exactly these, so a state left out here would wait for ever.

Operations:

- `DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now)` → `bool`
- `CanBeCancelled(Reward reward)` → `bool` — Whether the partner can take back what it credited: miles yes, a gift card no.
- `Request(WithdrawalId id, AccountId accountId, Points points, Reward reward, DateTimeOffset now)` → `Withdrawal`
  - raises: `WithdrawalRequestedDomainEvent`
- `AcceptRepeat(AccountId accountId, int points, Reward reward)` → `Result` — The same request again is fine: it was already taken. The same id for another request is refused.
  - refuses: `WithdrawalAlreadyRequestedDifferently`
- `ConfirmCredit()` → `Result` — The partner credited the points. While cancelling, only the answer to the cancellation decides.
- `Refuse(string reason)` → `Result` — The partner refused with a code of its own: it credited nothing under this key and never will. The points come back.
  - refuses: `WithdrawalAlreadyCredited`
  - raises: `WithdrawalRefusedDomainEvent`
- `StartCancelling()` → `Result` — The deadline of miles. Nothing comes back yet: the partner may have credited them and lost the answer.
  - refuses: `WithdrawalCannotBeCancelled`
- `ConfirmCancel()` → `Result` — The partner confirmed the cancellation: it holds nothing under this key. Only now do the points come back.
  - raises: `WithdrawalRefusedDomainEvent`
- `RejectCancel()` → `Result` — The partner rejected the cancellation — the member has spent the miles: it was a credit after all.

## Value objects

- `Points` — A number of points that moves: always more than zero.
  - `Create(int count)` → `Result<Points>`
    - refuses: `PointsMustBePositive`

## Domain events

- `TopUpCreditedDomainEvent(TopUpId TopUpId, AccountId AccountId, int Points)`
  - handled by `CreditTheAccount`
- `TopUpRequestedDomainEvent(TopUpId TopUpId, AccountId AccountId, Points Points, DateTimeOffset RequestedAt)`
  - handled by `AskThePartnerToHold`
- `TransferMadeDomainEvent(TransferId TransferId, AccountId From, AccountId To, Points Points, DateTimeOffset MadeAt)`
  - handled by `AnnounceTheTransfer`, `CreditTheRecipient`, `DebitTheSender`
- `WithdrawalRefusedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, int Points)`
  - handled by `ReturnThePoints`
- `WithdrawalRequestedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, Points Points, Reward Reward, DateTimeOffset RequestedAt)`
  - handled by `AskThePartnerToCredit`, `DebitTheAccount`

## Errors

| Code | HTTP | Error | Details |
|---|---|---|---|
| `bonus.account.already-frozen` | 409 | `AccountAlreadyFrozen` | `accountId`: Guid |
| `bonus.account.frozen-cannot-receive` | 422 | `FrozenAccountCannotReceive` | `accountId`: Guid |
| `bonus.account.frozen-cannot-send` | 422 | `FrozenAccountCannotSend` | `accountId`: Guid |
| `bonus.account.not-enough-points` | 422 | `NotEnoughPoints` | `accountId`: Guid, `balance`: int, `requested`: int |
| `bonus.account.not-found` | 404 | `AccountNotFound` | `accountId`: Guid |
| `bonus.account.not-frozen` | 422 | `AccountNotFrozen` | `accountId`: Guid |
| `bonus.points.not-positive` | 422 | `PointsMustBePositive` | `count`: int |
| `bonus.top-up.already-requested-differently` | 409 | `TopUpAlreadyRequestedDifferently` | `topUpId`: Guid |
| `bonus.top-up.not-found` | 404 | `TopUpNotFound` | `topUpId`: Guid |
| `bonus.transfer.already-made-differently` | 409 | `TransferAlreadyMadeDifferently` | `transferId`: Guid |
| `bonus.transfer.same-account` | 422 | `TransferToTheSameAccount` | `accountId`: Guid |
| `bonus.withdrawal.already-credited` | 409 | `WithdrawalAlreadyCredited` | `withdrawalId`: Guid |
| `bonus.withdrawal.already-requested-differently` | 409 | `WithdrawalAlreadyRequestedDifferently` | `withdrawalId`: Guid |
| `bonus.withdrawal.cannot-be-cancelled` | 422 | `WithdrawalCannotBeCancelled` | `withdrawalId`: Guid, `reward`: Reward |
| `bonus.withdrawal.not-found` | 404 | `WithdrawalNotFound` | `withdrawalId`: Guid |

## Commands

### ConfirmCancelCommand

`ConfirmCancelCommand(Guid WithdrawalId, Guid AccountId)`

Calls `Withdrawal.ConfirmCancel`. Raises `WithdrawalRefusedDomainEvent`.

In the same transaction:

- `WithdrawalRefusedDomainEvent` → `ReturnThePoints`: calls `Points.Create`; changes `Account` (`Account.TakeBack`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId`, `accountId` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `ReturnThePoints` |
| `bonus.points.not-positive` | 422 |  | `PointsMustBePositive` | `Points.Create` |

### ConfirmCreditCommand

`ConfirmCreditCommand(Guid WithdrawalId)`

Calls `Withdrawal.ConfirmCredit`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |

### ConfirmHoldCommand

`ConfirmHoldCommand(Guid TopUpId, Guid AccountId)`

Calls `TopUp.ConfirmHold`. Raises `TopUpCreditedDomainEvent`.

In the same transaction:

- `TopUpCreditedDomainEvent` → `CreditTheAccount`: calls `Points.Create`; changes `Account` (`Account.Accept`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `topUpId`, `accountId` | `ValueIsRequired` | binding |
| `bonus.top-up.not-found` | 404 |  | `TopUpNotFound` | handler |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `CreditTheAccount` |
| `bonus.points.not-positive` | 422 |  | `PointsMustBePositive` | `Points.Create` |

### ConfirmReleaseCommand

`ConfirmReleaseCommand(Guid TopUpId)`

Calls `TopUp.ConfirmRelease`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `topUpId` | `ValueIsRequired` | binding |
| `bonus.top-up.not-found` | 404 |  | `TopUpNotFound` | handler |

### ExpireTopUpCommand

`ExpireTopUpCommand(Guid TopUpId)`

Calls `TopUp.Expire`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `topUpId` | `ValueIsRequired` | binding |
| `bonus.top-up.not-found` | 404 |  | `TopUpNotFound` | handler |

### FreezeAccountCommand

`FreezeAccountCommand(Guid AccountId)`

Calls `Account.Freeze`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `accountId` | `ValueIsRequired` | binding |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | handler |
| `bonus.account.already-frozen` | 409 |  | `AccountAlreadyFrozen` | `Account.Freeze` |

### HearTheTransferCommand

`HearTheTransferCommand(Guid TransferId, Guid EventId)`

Calls `TransferNotice.Hear`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `transferId`, `eventId` | `ValueIsRequired` | binding |

### OpenAccountCommand

`OpenAccountCommand(Guid AccountId, int WelcomePoints)`

Calls `Points.Create`, `Account.Open`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `accountId`, `welcomePoints` | `ValueIsRequired` | binding |
| `bonus.points.not-positive` | 422 | `welcomePoints` | `PointsMustBePositive` | `Points.Create` |

### RefuseTopUpCommand

`RefuseTopUpCommand(Guid TopUpId, string Reason)`

Calls `TopUp.Refuse`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `topUpId`, `reason` | `ValueIsRequired` | binding |
| `bonus.top-up.not-found` | 404 |  | `TopUpNotFound` | handler |

### RefuseWithdrawalCommand

`RefuseWithdrawalCommand(Guid WithdrawalId, Guid AccountId, string Reason)`

Calls `Withdrawal.Refuse`. Raises `WithdrawalRefusedDomainEvent`.

In the same transaction:

- `WithdrawalRefusedDomainEvent` → `ReturnThePoints`: calls `Points.Create`; changes `Account` (`Account.TakeBack`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId`, `accountId`, `reason` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |
| `bonus.withdrawal.already-credited` | 409 |  | `WithdrawalAlreadyCredited` | `Withdrawal.Refuse` |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `ReturnThePoints` |
| `bonus.points.not-positive` | 422 |  | `PointsMustBePositive` | `Points.Create` |

### RejectCancelCommand

`RejectCancelCommand(Guid WithdrawalId)`

Calls `Withdrawal.RejectCancel`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |

### StartCancellingCommand

`StartCancellingCommand(Guid WithdrawalId)`

Calls `Withdrawal.StartCancelling`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |
| `bonus.withdrawal.cannot-be-cancelled` | 422 |  | `WithdrawalCannotBeCancelled` | `Withdrawal.StartCancelling` |

### TopUpPointsCommand

`TopUpPointsCommand(Guid TopUpId, Guid AccountId, int Points)` → `TopUpDto`

Calls `TopUp.AcceptRepeat`, `Points.Create`, `TopUp.Request`. Raises `TopUpRequestedDomainEvent`.

In the same transaction:

- `TopUpRequestedDomainEvent` → `AskThePartnerToHold`: publishes `PartnerHoldRequested`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `topUpId`, `accountId`, `points` | `ValueIsRequired` | binding |
| `bonus.top-up.already-requested-differently` | 409 |  | `TopUpAlreadyRequestedDifferently` | `TopUp.AcceptRepeat` |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | handler |
| `bonus.points.not-positive` | 422 | `points` | `PointsMustBePositive` | `Points.Create` |
| `bonus.account.frozen-cannot-receive` | 422 |  | `FrozenAccountCannotReceive` | `TopUp.Request` |

### TransferPointsCommand

`TransferPointsCommand(Guid TransferId, Guid From, Guid To, int Points)`

Calls `Transfer.AcceptRepeat`, `Points.Create`, `Transfer.Make`. Raises `TransferMadeDomainEvent`.

In the same transaction:

- `TransferMadeDomainEvent` → `AnnounceTheTransfer`: publishes `PointsTransferred`
- `TransferMadeDomainEvent` → `CreditTheRecipient`: changes `Account` (`Account.Receive`)
- `TransferMadeDomainEvent` → `DebitTheSender`: changes `Account` (`Account.Send`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `transferId`, `from`, `to`, `points` | `ValueIsRequired` | binding |
| `bonus.transfer.already-made-differently` | 409 |  | `TransferAlreadyMadeDifferently` | `Transfer.AcceptRepeat` |
| `bonus.points.not-positive` | 422 | `points` | `PointsMustBePositive` | `Points.Create` |
| `bonus.transfer.same-account` | 422 |  | `TransferToTheSameAccount` | `Transfer.Make` |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `CreditTheRecipient` |
| `bonus.account.frozen-cannot-receive` | 422 |  | `FrozenAccountCannotReceive` | `Account.Receive` |
| `bonus.account.frozen-cannot-send` | 422 |  | `FrozenAccountCannotSend` | `Account.Send` |
| `bonus.account.not-enough-points` | 422 |  | `NotEnoughPoints` | `Account.Send` |

### UnfreezeAccountCommand

`UnfreezeAccountCommand(Guid AccountId)`

Calls `Account.Unfreeze`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `accountId` | `ValueIsRequired` | binding |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | handler |
| `bonus.account.not-frozen` | 422 |  | `AccountNotFrozen` | `Account.Unfreeze` |

### WithdrawPointsCommand

`WithdrawPointsCommand(Guid WithdrawalId, Guid AccountId, int Points, Reward Reward)` → `WithdrawalDto`

Calls `Withdrawal.AcceptRepeat`, `Points.Create`, `Withdrawal.Request`. Raises `WithdrawalRequestedDomainEvent`.

In the same transaction:

- `WithdrawalRequestedDomainEvent` → `AskThePartnerToCredit`: publishes `PartnerCreditRequested`
- `WithdrawalRequestedDomainEvent` → `DebitTheAccount`: changes `Account` (`Account.Send`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId`, `accountId`, `points`, `reward` | `ValueIsRequired` | binding |
| `bonus.withdrawal.already-requested-differently` | 409 |  | `WithdrawalAlreadyRequestedDifferently` | `Withdrawal.AcceptRepeat` |
| `bonus.points.not-positive` | 422 | `points` | `PointsMustBePositive` | `Points.Create` |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `DebitTheAccount` |
| `bonus.account.frozen-cannot-send` | 422 |  | `FrozenAccountCannotSend` | `Account.Send` |
| `bonus.account.not-enough-points` | 422 |  | `NotEnoughPoints` | `Account.Send` |

## Queries

### CountOverdueTopUpsQuery

`CountOverdueTopUpsQuery()` → `int`

### CountOverdueWithdrawalsQuery

`CountOverdueWithdrawalsQuery()` → `int`

### FindWaitingTopUpsQuery

`FindWaitingTopUpsQuery(Guid? After, int Take)` → `IReadOnlyList<WaitingTopUp>`

### FindWaitingWithdrawalsQuery

`FindWaitingWithdrawalsQuery(Guid? After, int Take)` → `IReadOnlyList<WaitingWithdrawal>`

### GetTopUpQuery

`GetTopUpQuery(Guid TopUpId)` → `TopUpDto`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `bonus.top-up.not-found` | 404 |  | `TopUpNotFound` | handler |

### GetWithdrawalQuery

`GetWithdrawalQuery(Guid WithdrawalId)` → `WithdrawalDto`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |

### TotalBalanceQuery

`TotalBalanceQuery()` → `int`
