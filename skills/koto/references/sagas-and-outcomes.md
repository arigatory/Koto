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

The call does not sit in the command, and its outcome survives a crash and an outage of any length. One rule keeps money
from doubling: **what the other side may already have given the client comes back here only after it confirmed the
cancel** — ours + theirs is never above what there was. All code below is `samples/Bonus`.

### Choose the kind first

| | 1. Hold | 2. Effect with a cancel by key | 3. Effect without a cancel |
|---|---|---|---|
| Choose when | the other side only sets aside; the client has nothing until you confirm | the client has it at once; the system cancels by key **and forbids a later effect under that key** | the client has it at once; no such cancel |
| States | `AwaitingHold` → `Credited` / `Refused`, maybe with a release pending | `AwaitingPartner` → `Cancelling` → `Refused` / `Credited` | `AwaitingPartner` → `Credited` / `Refused` |
| The deadline | refuses at once; the release is pending | starts the cancel; returns nothing | changes nothing; a person is told |
| The job repeats | the hold; the release | the effect; the cancel | the effect, for as long as it takes |

The other system applies a key once and repeats its answer, refusals included. A cancel (a release) of a key it has not
seen succeeds and forbids the key, or a request still on its way lands after it; a hold may instead expire there by
itself. A system that can do neither is kind 3. It keeps a key and its ban at least as long as an operation may wait on
your side: one that forgets keys after a day credits a repeat again. Without a key, do not call it automatically.

### The intent

A command saves the aggregate in its waiting state with your own change (points debited), and a domain event handler
publishes the request: one transaction. It answers at once with the operation; the client reads the outcome by the id
(`awaiting-partner`, `cancelling`, `credited`, `refused` with a reason). The id comes from the client and is the key of
every call to the partner. Lock the account, then look the operation up, as
[the transfer](domain-as-spec.md#a-transfer-two-aggregates-that-change-together) does: the same data again is success
with the operation **as it is now** (it may say `credited` this time), other data is a refusal with your own code
(`bonus.withdrawal.already-requested-differently`). `general.aggregate.already-exists` is the library's answer where the
handler does not recognise a repeat.

### A step: the call and the command that records it

The consumer (the fast path) and the job (the guarantee) make the same step; `null` means unknown.

<!-- snippet:bonus/saga-step -->
```csharp
public static async Task<ICommand?> CreditStepAsync(
    this IPartnerProgramme partner, Guid withdrawalId, Guid accountId, int points, Reward reward, CancellationToken ct)
{
    var credit = await partner.CreditAsync(withdrawalId, accountId, points, reward, ct);
    if (credit.IsSuccess) return new ConfirmCreditCommand(withdrawalId);

    return IsRefusal(credit.Errors, CreditRefusals)
        ? new RefuseWithdrawalCommand(withdrawalId, accountId, credit.FirstError.Code)
        : null;
}

public static async Task<ICommand?> CancelStepAsync(this IPartnerProgramme partner, Guid withdrawalId, Guid accountId, CancellationToken ct)
{
    var cancel = await partner.CancelCreditAsync(withdrawalId, ct);
    if (cancel.IsSuccess) return new ConfirmCancelCommand(withdrawalId, accountId);

    // The partner rejected the cancellation: the member keeps the miles, so the withdrawal ends as credited.
    return IsRefusal(cancel.Errors, CancelRefusals) ? new RejectCancelCommand(withdrawalId) : null;
}
```
<!-- /snippet -->

<!-- snippet:bonus/saga-is-refusal -->
```csharp
/// <summary>
/// A refusal is the partner's own answer: a 4xx whose every code is one its contract lists for the call. Everything
/// else — a timeout, a broken connection, 5xx and 429 whatever their body (the client does not read it), an open
/// circuit, an empty or unreadable body, a code the list does not have — is unknown: the call may or may not have
/// been applied, so the step neither confirms nor refuses.
/// </summary>
public static bool IsRefusal(IReadOnlyList<Error> errors, IReadOnlyCollection<string> refusals) =>
    errors.Count > 0 && errors.All(error => refusals.Contains(error.Code));
```
<!-- /snippet -->

- **Refused** only by a 4xx whose every code the contract lists for that call. Never "any failure", never "any 4xx".
  The partner's codes are data (the refusal reason), not errors of your catalog — declared there, they show in the
  domain map as your answers. Test every row of the `Koto.Infrastructure.Http` error table through the real client
  (`Bonus.Tests/IsRefusalTests.cs`).
- **Confirmed** only by the partner: a 2xx that names the key it applied. A proxy's page or a 204 is unknown.
- A partner with its own error format: override `MapErrorResponse`. A partner that is your own Koto service keeps its
  refusal as an outcome (above): a rolled-back refusal may answer the next call differently.

<!-- snippet:bonus/saga-partner-client -->
```csharp
// The key makes the call safe to repeat: the client's own retries, the message's and the job's all send the same one.
private async Task<Result> ApplyAsync(string path, string key, object? body, CancellationToken ct)
{
    var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) }
        .WithIdempotencyKey(key);

    Result<Applied> answer;
    try
    {
        answer = await ReadResultAsync<Applied>(SendAsync(request, ct), ct);
    }
    catch (JsonException)
    {
        return new PartnerAnswerNotUnderstood();   // a 2xx that is not the partner's JSON
    }

    if (answer.IsFailure) return answer.Errors;

    // A success counts only when it names the key the partner applied.
    return answer.Value.Key == key ? Result.Ok : new PartnerAnswerNotUnderstood();
}

// A refusal is a 4xx with the partner's code. On 429 and 5xx the body is not read, whatever it says: the call may
// have been applied, so the answer is read by its status alone — unknown.
private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
{
    var response = await Http.SendAsync(request, ct);
    if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) response.Content = null;
    return response;
}

private sealed record Applied(string? Key);
```
<!-- /snippet -->

<!-- snippet:bonus/saga-consumer -->
```csharp
/// <summary>The fast path of a withdrawal: the step is made as soon as the intent is committed. It does not look at the deadline.</summary>
public sealed class CreditAtThePartner(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PartnerCreditRequested>> logger, IPartnerProgramme partner)
    : IntegrationEventConsumerBase<PartnerCreditRequested>(dispatcher, store, logger)
{
    protected override async ValueTask<ICommandBase> ToCommandAsync(PartnerCreditRequested requested, CancellationToken ct) =>
        await partner.CreditStepAsync(requested.WithdrawalId, requested.AccountId, requested.Points, requested.Reward, ct)
            ?? throw new PartnerDidNotAnswerException("withdrawal", requested.WithdrawalId);
}
```
<!-- /snippet -->

**No dead letters after an outage.** The message is the fast path and the job makes the step, so a message whose step the
partner did not answer is neither retried nor kept — a rule of the service in `UseWolverine`:

<!-- snippet:bonus/saga-discard -->
```csharp
// A message is the fast path of a step, and the job makes the step for everything that waits. So a message whose
// step the partner did not answer is neither retried nor kept: an outage leaves no dead letters, and the dead
// letter queue stays a sign of a real failure. Every other exception keeps Koto's retries.
opts.Policies.OnException<PartnerDidNotAnswerException>().Discard();
```
<!-- /snippet -->

It costs one `Error` line a message. Only the consumer of a step that a job makes too may throw this exception.

### The job: the guarantee and the only clock

`scheduling.AddJob<SettleWithdrawals>("0/15 * * * * ?")`. It takes every operation that waits in the database, makes the
step, and applies the deadline from the time the intent was recorded — **only the job does**.

<!-- snippet:bonus/saga-job -->
```csharp
/// <summary>
/// The guarantee of a withdrawal: every one that waits for the partner gets its step, whatever became of its message.
/// The job applies the deadline, from the time the withdrawal was requested.
/// </summary>
public sealed class SettleWithdrawals(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ScheduledJobBase> logger)
    : BatchJobBase<WaitingWithdrawal>(logger)
{
    public override string JobId => "bonus.settle-withdrawals";

    protected override async Task<IReadOnlyList<WaitingWithdrawal>> FetchBatchAsync(WaitingWithdrawal? after, int batchSize, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        // Nothing waits in silence: once a run, one line for a person about everything that waits past the deadline.
        if (after is null)
        {
            var overdue = await dispatcher.QueryAsync(new CountOverdueWithdrawalsQuery(), ct);
            if (overdue is { IsSuccess: true, Value: > 0 })
                Logger.LogError("{Count} withdrawals have waited for the partner past the deadline", overdue.Value);
        }

        var waiting = await dispatcher.QueryAsync(new FindWaitingWithdrawalsQuery(after?.WithdrawalId, batchSize), ct);
        return waiting.IsSuccess ? waiting.Value : [];
    }

    protected override async Task ProcessItemAsync(WaitingWithdrawal waiting, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();   // one scope per command
        var partner = scope.ServiceProvider.GetRequiredService<IPartnerProgramme>();
        var overdue = Withdrawal.DeadlineHasPassed(waiting.RequestedAt, clock.GetUtcNow());

        var command = waiting.Status switch
        {
            WithdrawalStatus.Cancelling => await partner.CancelStepAsync(waiting.WithdrawalId, waiting.AccountId, ct),

            // A credit the partner can cancel: the deadline starts the cancellation. Nothing comes back yet.
            _ when overdue && Withdrawal.CanBeCancelled(waiting.Reward) => new StartCancellingCommand(waiting.WithdrawalId),

            // Before the deadline, and after it for a credit the partner cannot cancel: ask under the same key for as
            // long as it takes. Returning the points without knowing would give them twice.
            _ => await partner.CreditStepAsync(waiting.WithdrawalId, waiting.AccountId, waiting.Points, waiting.Reward, ct),
        };

        if (command is null) return;   // unknown: the next run asks again

        var recorded = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command, ct);
        if (recorded.IsFailure)
            throw new InvalidOperationException($"{command} was refused: {recorded.FirstError.Code}. The next run makes the step again.");
    }
}
```
<!-- /snippet -->

- **A command of the job may arrive after the consumer's outcome**: each checks the state and does not trust what the job
  read. Every outcome command is idempotent by the state.
- **Who waits is one expression** in the domain (`Withdrawal.WaitsForThePartner`), used by the repository's query and by
  the test double: with two copies the test checks its own. Pages are cut by the id; `>` does not compile for a typed
  id: `var lastId = new WithdrawalId(last); waiting.Where(w => w.Id.CompareTo(lastId) > 0).OrderBy(w => w.Id)`. The
  queries and the repository: `Bonus.Application/Withdrawals/WaitingWithdrawals.cs`, `Bonus.Worker/Storage/Repositories.cs`.
- **Nothing waits in silence**: a code you did not list is unknown for ever. Once a run, one `Error` line counts all that
  waited past the deadline, in any waiting state — `Cancelling` and a pending release too.
- The job calls one at a time: give the partner's client a short timeout.

### The aggregate, by kind

Kind 2. A credit confirms only from `AwaitingPartner` (a late success while cancelling changes nothing: the cancel's
answer decides); the partner's own refusal returns the points from either waiting state. A command whose method returns
points locks the account first.

<!-- snippet:bonus/saga-states -->
```csharp
public enum WithdrawalStatus
{
    /// <summary>The points have left the account; the partner has not answered yet.</summary>
    AwaitingPartner,

    /// <summary>The deadline has passed and the partner is asked to cancel. Nothing has come back yet.</summary>
    Cancelling,

    Credited,
    Refused,
}
```
<!-- /snippet -->

<!-- snippet:bonus/saga-deadline-cancel -->
```csharp
/// <summary>The deadline of miles. Nothing comes back yet: the partner may have credited them and lost the answer.</summary>
public Result StartCancelling()
{
    if (!CanBeCancelled(Reward)) return new WithdrawalCannotBeCancelled(Id, Reward);

    if (Status == WithdrawalStatus.AwaitingPartner) Status = WithdrawalStatus.Cancelling;
    return Result.Ok;
}

/// <summary>The partner confirmed the cancellation: it holds nothing under this key. Only now do the points come back.</summary>
public Result ConfirmCancel()
{
    if (Status == WithdrawalStatus.Cancelling) ComeBack(DeadlinePassed);
    return Result.Ok;
}

/// <summary>The partner rejected the cancellation — the member has spent the miles: it was a credit after all.</summary>
public Result RejectCancel()
{
    if (Status == WithdrawalStatus.Cancelling) Status = WithdrawalStatus.Credited;
    return Result.Ok;
}
```
<!-- /snippet -->

Kind 3 is the same aggregate without the cancel: `StartCancelling` refuses it, the job's middle branch skips it, the
client still reads `awaiting-partner`. Returning the points without knowing would give them twice.

Kind 1, a hold (`TopUp`: the points come to you). The deadline refuses at once — a hold nobody released is money
waiting, never money twice.

<!-- snippet:bonus/saga-deadline-hold -->
```csharp
/// <summary>The partner holds the points: they arrive here. A hold that comes after the refusal is released.</summary>
public Result ConfirmHold()
{
    if (Status == TopUpStatus.AwaitingHold)
    {
        Status = TopUpStatus.Credited;
        AddDomainEvent(new TopUpCreditedDomainEvent(Id, AccountId, Points));   // its handler credits the account
    }
    else if (Status == TopUpStatus.Refused)
    {
        ReleasePending = true;
    }

    return Result.Ok;
}

/// <summary>
/// The deadline refuses at once: a hold gave the member nothing, so a hold released late is points that waited,
/// never points twice. The partner may hold them all the same (the answer was lost): the release is pending.
/// </summary>
public Result Expire()
{
    if (Status != TopUpStatus.AwaitingHold) return Result.Ok;

    Status = TopUpStatus.Refused;
    RefusalReason = DeadlinePassed;
    ReleasePending = true;
    return Result.Ok;
}

/// <summary>The partner confirmed the release: it holds nothing under this key.</summary>
public Result ConfirmRelease()
{
    ReleasePending = false;
    return Result.Ok;
}
```
<!-- /snippet -->

<!-- snippet:bonus/saga-kind-hold -->
```csharp
ICommand? command = waiting switch
{
    { ReleasePending: true } => await partner.ReleaseStepAsync(waiting.TopUpId, ct),

    // A hold gave the member nothing: the deadline refuses at once, and the release is repeated until confirmed.
    _ when TopUp.DeadlineHasPassed(waiting.RequestedAt, clock.GetUtcNow()) => new ExpireTopUpCommand(waiting.TopUpId),

    _ => await partner.HoldStepAsync(waiting.TopUpId, waiting.AccountId, waiting.Points, ct),
};
```
<!-- /snippet -->

The partner's own refusal leaves nothing to release. Capturing a hold later is a new intent of kind 2 or 3.

### Around it

- In an outage the client's circuit breaker opens and the fast path fails at once: expected, the job does the step.
- **Test** with a fake partner that applies and loses the answer, then stays down past the deadline; with messages that
  never arrive; with `kill -9`. At no moment may ours + theirs exceed what there was; at the end they are equal
  (`samples/Bonus/Bonus.Tests`, `load/`).
- The sample is a worker without endpoints; in a web service the same host runs the endpoints, the consumers and the
  job, and the status is a `QueryEndpoint` over the query by id.
- An aggregate that every intent and outcome changes (a meetup each join counts): `LockAsync` it first in those commands.
- Not a call by the caller before the command (a crash between leaves an effect nobody knows of), not an endpoint step,
  not a Wolverine `Saga` (a second road to storage).

## After a crash

After a crash Wolverine (`Balanced`, the default) takes over a dead node's messages once the node is declared stale.
With one replica, `opts.Durability.Mode = DurabilityMode.Solo` takes them over at start — advised, not required: the
saga's outcome comes from the job either way. During a deployment with overlap two Solo nodes run together and a message
may be handled twice: Koto's consumers are ready for that, a plain Wolverine handler must be idempotent. Several
replicas: lower `StaleNodeTimeout` with care, a small value ejects a node that only paused. A message whose command had
committed is skipped without calling `ToCommandAsync`. Measured delays: the Koto.Messaging.Wolverine README.
