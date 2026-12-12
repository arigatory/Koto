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
- `Freeze()` → `Result`
  - refuses: `AccountAlreadyFrozen`
- `Unfreeze()` → `Result`
  - refuses: `AccountNotFrozen`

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

Points that leave the account for the partner's loyalty programme. Its id comes from the client.

Rules in numbers:

- `PartnerDeadline` = 2 minutes — A withdrawal waits this long for the partner; then it is refused and the points come back.

Operations:

- `DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now)` → `bool`
- `Request(WithdrawalId id, AccountId accountId, Points points, DateTimeOffset now)` → `Withdrawal`
  - raises: `WithdrawalRequestedDomainEvent`
- `ConfirmCredit()` → `Result` — The partner credited the points. A credit that comes after the refusal is recorded and cancelled.
  - raises: `CreditCameAfterRefusalDomainEvent`, `WithdrawalCreditedDomainEvent`
- `Refuse(string reason)` → `Result` — The partner refused, or did not answer before the deadline: the points come back.
  - refuses: `WithdrawalAlreadyCredited`
  - raises: `WithdrawalRefusedDomainEvent`

## Value objects

- `Points` — A number of points that moves: always more than zero.
  - `Create(int count)` → `Result<Points>`
    - refuses: `PointsMustBePositive`

## Domain events

- `CreditCameAfterRefusalDomainEvent(WithdrawalId WithdrawalId)`
  - handled by `CancelAtThePartner`
- `TransferMadeDomainEvent(TransferId TransferId, AccountId From, AccountId To, Points Points, DateTimeOffset MadeAt)`
  - handled by `AnnounceTheTransfer`, `CreditTheRecipient`, `DebitTheSender`
- `WithdrawalCreditedDomainEvent(WithdrawalId WithdrawalId)`
- `WithdrawalRefusedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, int Points)`
  - handled by `CancelAtThePartner`, `ReturnThePoints`
- `WithdrawalRequestedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, Points Points, DateTimeOffset RequestedAt)`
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
| `bonus.transfer.already-made-differently` | 409 | `TransferAlreadyMadeDifferently` | `transferId`: Guid |
| `bonus.transfer.same-account` | 422 | `TransferToTheSameAccount` | `accountId`: Guid |
| `bonus.withdrawal.already-credited` | 409 | `WithdrawalAlreadyCredited` | `withdrawalId`: Guid |
| `bonus.withdrawal.already-requested` | 409 | `WithdrawalAlreadyRequested` | `withdrawalId`: Guid |
| `bonus.withdrawal.not-found` | 404 | `WithdrawalNotFound` | `withdrawalId`: Guid |

## Commands

### ConfirmPartnerCreditCommand

`ConfirmPartnerCreditCommand(Guid WithdrawalId)`

Calls `Withdrawal.ConfirmCredit`. Raises `CreditCameAfterRefusalDomainEvent`, `WithdrawalCreditedDomainEvent`.

In the same transaction:

- `CreditCameAfterRefusalDomainEvent` → `CancelAtThePartner`: publishes `PartnerCreditCancelRequested`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |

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

### RefuseWithdrawalCommand

`RefuseWithdrawalCommand(Guid WithdrawalId, Guid AccountId, string Reason)`

Calls `Withdrawal.Refuse`. Raises `WithdrawalRefusedDomainEvent`.

In the same transaction:

- `WithdrawalRefusedDomainEvent` → `CancelAtThePartner`: publishes `PartnerCreditCancelRequested`
- `WithdrawalRefusedDomainEvent` → `ReturnThePoints`: calls `Points.Create`; changes `Account` (`Account.TakeBack`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId`, `accountId`, `reason` | `ValueIsRequired` | binding |
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |
| `bonus.withdrawal.already-credited` | 409 |  | `WithdrawalAlreadyCredited` | `Withdrawal.Refuse` |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `ReturnThePoints` |
| `bonus.points.not-positive` | 422 |  | `PointsMustBePositive` | `Points.Create` |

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

`WithdrawPointsCommand(Guid WithdrawalId, Guid AccountId, int Points)`

Calls `Points.Create`, `Withdrawal.Request`. Raises `WithdrawalRequestedDomainEvent`.

In the same transaction:

- `WithdrawalRequestedDomainEvent` → `AskThePartnerToCredit`: publishes `PartnerCreditRequested`
- `WithdrawalRequestedDomainEvent` → `DebitTheAccount`: changes `Account` (`Account.Send`)

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `withdrawalId`, `accountId`, `points` | `ValueIsRequired` | binding |
| `bonus.withdrawal.already-requested` | 409 |  | `WithdrawalAlreadyRequested` | handler |
| `bonus.points.not-positive` | 422 | `points` | `PointsMustBePositive` | `Points.Create` |
| `bonus.account.not-found` | 404 |  | `AccountNotFound` | `DebitTheAccount` |
| `bonus.account.frozen-cannot-send` | 422 |  | `FrozenAccountCannotSend` | `Account.Send` |
| `bonus.account.not-enough-points` | 422 |  | `NotEnoughPoints` | `Account.Send` |

## Queries

### FindOverdueWithdrawalsQuery

`FindOverdueWithdrawalsQuery(DateTimeOffset? RequestedAfter, int Take)` → `IReadOnlyList<OverdueWithdrawal>`

### GetWithdrawalQuery

`GetWithdrawalQuery(Guid WithdrawalId)` → `WithdrawalDto`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `bonus.withdrawal.not-found` | 404 |  | `WithdrawalNotFound` | handler |

### TotalBalanceQuery

`TotalBalanceQuery()` → `int`
