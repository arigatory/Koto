# Refusing and still saving; calling another system and recording the result

Two cases the transaction of one command does not cover by itself. The rest of the service is in
[dotnet-service.md](dotnet-service.md); the compiled reference is `samples/Shop` (the promo code).

## A refusal that must still save a change: an outcome

A refusal rolls back, so an ending that must be saved and still refuse the client — a wrong code counted, a reused token revoking its family — is a success with an `Outcome`, and the endpoint answers it. A command saves everything or nothing: past the point where an ending must be kept it does not refuse, and a late refusal is an outcome too:

<!-- snippet:koto/outcomes -->
```csharp
/// <summary>How applying a promo code to an order ends. Each ending is saved.</summary>
public abstract record PromoCodeOutcome : Outcome;

public sealed record PromoCodeApplied(int DiscountPercent) : PromoCodeOutcome;

public sealed record PromoCodeUnknown(int AttemptsLeft) : PromoCodeOutcome;
```
<!-- /snippet -->

<!-- snippet:koto/outcome-endpoint -->
```csharp
public sealed class ApplyPromoCodeEndpoint(PromoCodeGuesses guesses)
    : CommandEndpoint<ApplyPromoCodeCommand, PromoCodeOutcome, DiscountDto>
{
    private PromoCodeGuesses.Guess? _guess;

    public override void Configure()
    {
        Post("/orders/{orderId}/promo-code");
        AllowAnonymous();
    }

    protected override Task<AppResult> CheckAsync(ApplyPromoCodeCommand command, CancellationToken ct)
    {
        _guess = guesses.Take(HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        if (_guess is null) return Task.FromResult<AppResult>(new TooManyPromoCodeGuesses());

        // Given back when the response is done, unless kept — also when the command throws and AfterAsync never runs.
        HttpContext.Response.RegisterForDispose(_guess);
        return Task.FromResult(AppResult.Ok);
    }

    protected override Task AfterAsync(ApplyPromoCodeCommand command, AppResult<PromoCodeOutcome> result, CancellationToken ct)
    {
        if (result.IsSuccess && result.Value is PromoCodeUnknown) _guess!.Keep();
        return Task.CompletedTask;
    }

    protected override AppResult<DiscountDto> Answer(PromoCodeOutcome outcome) => outcome switch
    {
        PromoCodeApplied applied => new DiscountDto(applied.DiscountPercent),
        PromoCodeUnknown unknown => new PromoCodeNotFound(unknown.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}
```
<!-- /snippet -->

The file's `using`s: `Koto.Api.FastEndpoints.Endpoints` (`CommandEndpoint`), `Koto.Application` (`AppResult`),
`Koto.Domain` (`Outcome`), then your own.

`Answer` maps a success, a refusal of the command leaves as it is; `KOTO009` wants every concrete outcome named (`AccountLocked or AccountDisabled =>`). No body: `TResult` is `NoBody` (`OtpSent => NoBody.Value`, 204). Minimal API / MVC: `ToHttpResultAsync(http, answer: Answer)`. An error only the endpoint answers lives in the domain; its HTTP test names it: `response.Should().BeRefusalWith<PromoCodeNotFound>()`.

The steps around a command (`CheckAsync`, `AfterAsync`) are in [dotnet-service.md](dotnet-service.md#api).

## A call to another system whose result is stored: a saga

A wallet hold, points credited at a partner: the call must not sit in the command, and its outcome must survive a crash
and an outage of any length. The rule that keeps money from doubling: **what the other side may already have given the
client comes back here only after it confirmed the cancel.** At every moment *ours + theirs* is at most what there was.

### Choose the kind first

| | 1. Hold | 2. Effect with a cancel by key | 3. Effect without a cancel |
|---|---|---|---|
| Choose when | the other side only sets aside; the client has nothing until you confirm | the client has it at once; the system cancels by key **and then refuses a later effect under that key** | the client has it at once; no such cancel |
| Waiting states | AwaitingHold; `Refused` with a release pending | AwaitingPartner, Cancelling | AwaitingPartner |
| The deadline | refuses at once; the release is pending | moves to Cancelling; returns nothing | alerts a person; changes nothing |
| The job repeats | the hold; the release | the effect; the cancel | the effect (or its status query), for as long as it takes |

A cancel that does not forbid a later effect is kind 3: the request still on its way would land after it. The cancel of
a key the system has not seen yet succeeds too, and forbids that key. The same for a hold: **the release by key forbids
a later hold under that key, or a hold expires by itself on the other side** — otherwise treat the hold as kind 3.
All kinds need a system that applies one key once and answers a repeat the same way, for as long as you repeat (some forget keys after
a day: past that, ask by your reference or alert). Without a key, do not call it automatically.

### The skeleton

1. A command records the **intent** (the aggregate waits) with your own change (points debited); its domain event handler
   publishes `…Requested`. One transaction. The request is answered at once; the client reads the outcome by the intent's
   id (its `Guid`, from the client): `awaiting-partner`, `cancelling`, `credited`, `refused` with a reason.
2. **The message is the fast path**: a consumer calls the system in `ToCommandAsync`, the intent's id as the idempotency
   key (`WithIdempotencyKey` in the client, on every call), and returns one command. Unknown answer: throw — Koto's
   retries, then dead letters. Nothing relies on them; keep the default policy.
3. **The guarantee is a job over the states in the database** (`BatchJobBase<TItem>`): it takes every aggregate that
   waits and makes the same step. A dead-lettered message costs nothing.
4. **The job applies the deadline**, from the time the intent was recorded. The consumer does not look at it.
5. **Every command of an outcome is idempotent by the state**: a repeat, or a late answer, changes nothing.
6. **Nothing waits in silence**: a code you did not list is unknown for ever. Whatever waits far longer than the
   deadline, in any kind and state (cancelling, a pending release too), the job shows to a person — one `Error` line a
   run with their number, as in kind 3 below.

### Kind 2 in code

```csharp
public enum WithdrawalStatus { AwaitingPartner, Cancelling, Credited, Refused }

public sealed class Withdrawal : AggregateRoot<WithdrawalId>
{
    public static readonly TimeSpan PartnerDeadline = TimeSpan.FromMinutes(2);
    // AccountId, Points, RequestedAt, Status, RefusalReason; Request(…, now) raises WithdrawalRequestedDomainEvent

    public static bool DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now) => now - requestedAt > PartnerDeadline;

    public Result ConfirmCredit()      // late while Cancelling: only the answer to the cancel decides
    {
        if (Status == WithdrawalStatus.AwaitingPartner) Status = WithdrawalStatus.Credited;
        return Result.Ok;
    }

    public Result StartCancelling()    // the deadline: nothing comes back yet
    {
        if (Status == WithdrawalStatus.AwaitingPartner) Status = WithdrawalStatus.Cancelling;
        return Result.Ok;
    }

    public Result Refuse(string reason)    // the partner's own refusal: it credited nothing
    {
        if (Status is WithdrawalStatus.AwaitingPartner or WithdrawalStatus.Cancelling) ComeBack(reason);
        return Result.Ok;
    }

    public Result ConfirmCancel()
    {
        if (Status == WithdrawalStatus.Cancelling) ComeBack("bonus.withdrawal.deadline-passed");
        return Result.Ok;
    }

    public Result RejectCancel()       // too late, the client has spent them: it was a credit after all
    {
        if (Status == WithdrawalStatus.Cancelling) Status = WithdrawalStatus.Credited;
        return Result.Ok;
    }

    private void ComeBack(string reason)
    {
        Status = WithdrawalStatus.Refused;
        RefusalReason = reason;
        AddDomainEvent(new WithdrawalRefusedDomainEvent(Id, AccountId, Points));   // its handler returns the points
    }
}
```

One command per method (confirm, start cancelling, refuse, confirm the cancel, reject the cancel); a handler loads and calls it. A command
whose method returns points locks the account first: `await accounts.LockAsync([new AccountId(command.AccountId)], ct);`.

**A refusal is the other system's own answer with its code**, which it keeps under the key and repeats. A timeout, a
broken connection, 5xx, 429, an open circuit, an empty or unreadable body, a code you did not list: **unknown** —
neither confirm nor refuse. So list the codes; never "any failure", never "any 4xx". A partner that answers in its own
format: override `MapErrorResponse` to turn its refusals into errors of your catalog. A partner that is your own Koto
service saves its refusal as an outcome (above): a rolled-back refusal may answer the next call differently.

```csharp
// One step per waiting state, for the message and the job alike. null: unknown.
public static class PartnerSteps
{
    public static async Task<ICommand?> CreditStepAsync(this IPartnerProgramme partner, Guid withdrawalId, Guid accountId, int points, CancellationToken ct)
    {
        var credit = await partner.CreditAsync(withdrawalId, accountId, points, ct);   // Idempotency-Key: the withdrawal's id
        if (credit.IsSuccess) return new ConfirmCreditCommand(withdrawalId);
        return credit.Errors.Any(e => e.Code is "partner.account.closed" or "partner.account.limit-exceeded")
            ? new RefuseWithdrawalCommand(withdrawalId, accountId, credit.FirstError.Code)
            : null;
    }

    public static async Task<ICommand?> CancelStepAsync(this IPartnerProgramme partner, Guid withdrawalId, Guid accountId, CancellationToken ct)
    {
        var cancel = await partner.CancelAsync(withdrawalId, ct);
        if (cancel.IsSuccess) return new ConfirmCancelCommand(withdrawalId, accountId);
        return cancel.Errors.Any(e => e.Code is "partner.credit.already-spent") ? new RejectCancelCommand(withdrawalId) : null;
    }
}

// The fast path, in a consumer of PartnerCreditRequested that takes IPartnerProgramme:
protected override async ValueTask<ICommandBase> ToCommandAsync(PartnerCreditRequested requested, CancellationToken ct) =>
    await partner.CreditStepAsync(requested.WithdrawalId, requested.AccountId, requested.Points, ct)
        ?? throw new PartnerUnknownException(requested.WithdrawalId);   // your exception
```

```csharp
// scheduling.AddJob<SettleWithdrawals>("0/15 * * * * ?") inside AddKotoScheduling
public sealed class SettleWithdrawals(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ScheduledJobBase> logger)
    : BatchJobBase<WaitingWithdrawal>(logger)
{
    public override string JobId => "bonus.settle-withdrawals";

    // A query: status is AwaitingPartner or Cancelling, id > after, ordered by id (a unique key, or items are skipped).
    protected override async Task<IReadOnlyList<WaitingWithdrawal>> FetchBatchAsync(WaitingWithdrawal? after, int batchSize, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var found = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .QueryAsync(new FindWaitingWithdrawalsQuery(after?.WithdrawalId, batchSize), ct);
        return found.IsSuccess ? found.Value : [];
    }

    protected override async Task ProcessItemAsync(WaitingWithdrawal waiting, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();   // one scope per command
        var partner = scope.ServiceProvider.GetRequiredService<IPartnerProgramme>();

        var command = waiting.Status switch
        {
            WithdrawalStatus.Cancelling => await partner.CancelStepAsync(waiting.WithdrawalId, waiting.AccountId, ct),
            _ when Withdrawal.DeadlineHasPassed(waiting.RequestedAt, clock.GetUtcNow()) => new StartCancellingCommand(waiting.WithdrawalId),
            _ => await partner.CreditStepAsync(waiting.WithdrawalId, waiting.AccountId, waiting.Points, ct),
        };

        if (command is not null)   // unknown: the next run asks again
            _ = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command, ct);
    }
}
```

The job alone drives the cancel: it needs no message of its own. A cancellation the client asks for is the same
transition as the deadline, StartCancelling.

### What changes for the other kinds

**Kind 1, a hold.** `Refused` can still owe a release (ReleasePending); the job takes AwaitingHold and every pending
release. The deadline refuses at once — a hold nobody released is money waiting, never money twice.

```csharp
public Result ConfirmHold()
{
    if (Status == ParticipationStatus.AwaitingHold) Status = ParticipationStatus.Confirmed;
    else if (Status == ParticipationStatus.Refused) ReleasePending = true;   // came after the refusal: release it
    return Result.Ok;
}

public Result Expire()    // the deadline, or the client cancels before the hold is known
{
    if (Status != ParticipationStatus.AwaitingHold) return Result.Ok;
    Status = ParticipationStatus.Refused;
    ReleasePending = true;
    AddDomainEvent(new ParticipationRefusedDomainEvent(Id));
    return Result.Ok;
}
```

The partner's own refusal moves to `Refused` with nothing to release; a confirmed release clears ReleasePending. Turning
a hold into a payment later is a new intent of kind 3 (or 2).

**Kind 3, no cancel.** No Cancelling, no refusal by time: you cannot know, and returning would give the money twice.
The only ways out are success and the partner's own refusal. The job asks every time (the credit step alone), and past
the deadline says so once a run; the client still reads `awaiting-partner`.

```csharp
// In FetchBatchAsync, with the dispatcher of its scope. The first page: once a run.
if (after is null)
{
    var overdue = await dispatcher.QueryAsync(new CountWaitingWithdrawalsQuery(clock.GetUtcNow() - Withdrawal.PartnerDeadline), ct);
    if (overdue.IsSuccess && overdue.Value > 0)
        Logger.LogError("{Count} withdrawals have waited for the partner past the deadline", overdue.Value);
}
```

### Around it

- **Test it** with a fake partner that applies and loses the answer, then stays down past the deadline; `kill -9` your
  process meanwhile. At no moment may ours + theirs exceed what there was; at the end they are equal.
- **Ids from the client** (`meetupId` in the body): a command that creates or moves something recognises its own
  repeat — the same data, the same success; other data, a refusal with its own code. `general.aggregate.already-exists`
  is the library's answer where the handler does not recognise the repeat. A transfer is such an operation: see "A
  transfer" in [domain-as-spec.md](domain-as-spec.md#a-transfer-two-aggregates-that-change-together).
- **Every join and confirmation changes the meetup**: 20 joins at once accepted 36 of 100 with 5 attempts (the rest 409);
  `LockAsync([meetupId])` as the first line of the join and of its confirmation made it 100 of 100 — they wait for each
  other instead of repeating.
- Not a call by the caller before the command (a crash between leaves a hold nobody knows of), not an endpoint step,
  not a Wolverine `Saga` (a second road to storage).

## After a crash

After a crash Wolverine (`Balanced`, the default) takes over a dead node's messages only once the node is declared stale.
One replica: `opts.Durability.Mode = DurabilityMode.Solo` takes them over at start; during a deployment with overlap two
Solo nodes run together for a while and a message may be handled twice — Koto's consumers are ready for that, a plain
Wolverine handler must be idempotent. Several replicas: lower `StaleNodeTimeout` with care — a small value ejects a node
that only paused. Measured after `kill -9` (saga probe): a consumer's message waits for the claim of the dead copy, 29 s
in Solo (5 s if the process died before the consumer took it; 64–81 s in Balanced); a message whose command had
committed is skipped without calling `ToCommandAsync`.
