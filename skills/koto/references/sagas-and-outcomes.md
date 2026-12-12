# Refusing and still saving; calling another system and recording the result

Two cases the transaction of one command does not cover by itself. The rest of the service is in
[dotnet-service.md](dotnet-service.md); the compiled reference is `samples/Shop` (the promo code).

## A refusal that must still save a change: an outcome

A refusal rolls back, so an ending that must be saved and still refuse the client — a wrong code counted, a reused token revoking its family — is a success with an `Outcome`, and the endpoint answers it:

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

`Answer` maps a success, a refusal of the command leaves as it is; `KOTO009` wants every concrete outcome named (`AccountLocked or AccountDisabled =>`). No body: `TResult` is `NoBody` (`OtpSent => NoBody.Value`, 204). Minimal API / MVC: `ToHttpResultAsync(http, answer: Answer)`. An error only the endpoint answers lives in the domain; its HTTP test names it: `response.Should().BeRefusalWith<PromoCodeNotFound>()`.

The steps around a command (`CheckAsync`, `AfterAsync`) are in [dotnet-service.md](dotnet-service.md#api).

## A call to another system whose result is stored: a saga

A wallet hold, a booking at a partner: the call must not sit in the command, and its outcome must survive a crash (the
saga probe of 2026-12: one hold per key under every `kill -9`):

1. The command records the **intent** — the aggregate waits (`AwaitingHold`) — and its domain event handler publishes
   `HoldRequested`; both commit together. The client gets `200 {"status":"awaiting-hold","participationId":…}` at once
   and reads the outcome by that id.
2. A consumer calls the system in `ToCommandAsync`, the intent's id as the idempotency key, and returns one command:
   confirm or refuse. A client of `AddServiceHttpClient` is an ordinary constructor parameter. While the system is down,
   throw: Koto's policy retries (about 2 min), then dead-letters.
3. A confirmation is idempotent; a refusal releases whatever the key may hold; a cancellation meanwhile releases the
   hold when the confirmation comes.

```csharp
protected override async ValueTask<ICommandBase> ToCommandAsync(HoldRequested requested, CancellationToken ct)
{
    var hold = await wallet.HoldAsync(requested.ParticipationId, requested.Coins, ct);   // Idempotency-Key: the intent's id
    if (hold.IsSuccess) return new ConfirmHold(requested.MeetupId, requested.ParticipationId, hold.Value);
    if (IsRefusal(hold.Errors) || clock.GetUtcNow() - requested.OccurredAt > Deadline)
        return new RefuseHold(requested.MeetupId, requested.ParticipationId, hold.FirstError.Code);
    throw new WalletUnavailableException(requested.ParticipationId);                     // retried
}
```

- **A deadline**, closed twice: the consumer refuses once it has passed, and a scheduled job (`BatchJobBase<TItem>`)
  sends the same refusal for every intent older than it — it closes those whose message died in the dead letter queue.
  A hold that comes after the refusal is recorded and released, like after a cancellation. Another job reads
  `IMessageStore.DeadLetters` and logs an `Error` per new message type for an alert.
- **Ids from the client** (`meetupId` in the body): a retry after a lost answer gets `409 general.aggregate.already-exists`,
  not a second meetup and deposit. An operation that creates nothing (a transfer) is an aggregate itself, its id from the client.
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
