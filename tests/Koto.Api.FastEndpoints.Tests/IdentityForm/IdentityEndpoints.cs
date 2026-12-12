using System.Security.Claims;
using FastEndpoints;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Tests.IdentityForm;

// The form check of owner's decision A1 (round 4): the six endpoints with attempt limits from Task 16 of the Identity plan
// (repos/identity/docs/superpowers/plans/2026-12-11-identity-service.md), written on Koto's endpoints without a base
// class of their own. The commands and errors are those of the plan; AttemptGuard and PasswordHashingGate keep the
// plan's signatures over a small in-memory store. Endpoints resolve their services in the steps (Resolve<T>()) only
// because every test host of this project maps every endpoint of the assembly; a service writes a constructor.

// ── Application (Tasks 5–7, 16 of the plan) ─────────────────────────────────────

public sealed record Caller(Guid UserId, Guid SessionId, int Generation);

public sealed record RegisterUserCommand(string Email, string Password) : App.ICommand;

public sealed record RequestEmailConfirmationCommand(string Email) : App.ICommand;

public sealed record RequestPasswordResetCommand(string Email) : App.ICommand;

public sealed record ResetPasswordCommand(string Token, string NewPassword) : App.ICommand;

public sealed record ChangePasswordCommand(Caller Caller, string CurrentPassword, string NewPassword) : App.ICommand;

public sealed record SignInCommand(string Email, string Password) : App.ICommand<TokenPair>;

public sealed record TokenPair(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);

public sealed record CredentialsAreWrong() : Error("identity.credentials.unauthorized", "The email or the password is wrong.");

public sealed record EmailIsNotConfirmed() : Error("identity.email.not-confirmed", "Confirm the email first.");

public sealed record CurrentPasswordIsWrong() : Error("identity.current-password.wrong", "The current password is wrong.");

public sealed record TooManyAttempts(int RetryAfterSeconds) : Error("identity.attempts.rate-limited", "Too many attempts. Try later.");

// ── HTTP boundary (Task 16): limits and the hashing queue ───────────────────────

public enum PasswordCheck { Right, Wrong, NotDone }

/// <summary>Refusal not null: the password is not checked. The holder is this attempt's place in each counter.</summary>
public sealed record Admission(TooManyAttempts? Refusal, string Holder, string PairKey, string AddressKey);

/// <summary>The plan's AttemptGuard over places in memory: a counter is a set of holders, as IAttemptCounters keeps it.</summary>
public sealed class AttemptGuard
{
    public const int PairLimit = 5;
    public const int AddressLimit = 20;
    public const int IpLimit = 10;
    public const int RetryAfterSeconds = 900;

    private readonly Dictionary<string, HashSet<string>> _places = [];

    public int Taken(string key)
    {
        lock (_places)
            return _places.TryGetValue(key, out var holders) ? holders.Count : 0;
    }

    public Task<Admission> AdmitSignInAsync(string address, string ip, CancellationToken ct) =>
        Task.FromResult(Admit(address, ip, ipKey: $"signin:{ip}"));

    public Task<Admission> AdmitPasswordCheckAsync(string address, string ip, CancellationToken ct) =>
        Task.FromResult(Admit(address, ip, ipKey: null));

    public Task SettleAsync(Admission admission, PasswordCheck check, CancellationToken ct)
    {
        lock (_places)
        {
            switch (check)
            {
                case PasswordCheck.Right:
                    _places.Remove(admission.PairKey);
                    GiveBack(admission.AddressKey, admission.Holder);
                    break;
                case PasswordCheck.NotDone:
                    GiveBack(admission.PairKey, admission.Holder);
                    GiveBack(admission.AddressKey, admission.Holder);
                    break;
            }
        }

        return Task.CompletedTask;
    }

    public Task<TooManyAttempts?> AdmitRegistrationAsync(string ip, CancellationToken ct) =>
        Task.FromResult(TryTake($"register:{ip}", Guid.NewGuid().ToString(), IpLimit) ? null : new TooManyAttempts(RetryAfterSeconds));

    public Task<TooManyAttempts?> AdmitEmailRequestAsync(string ip, CancellationToken ct) =>
        Task.FromResult(TryTake($"mail-req:{ip}", Guid.NewGuid().ToString(), IpLimit) ? null : new TooManyAttempts(RetryAfterSeconds));

    private Admission Admit(string address, string ip, string? ipKey)
    {
        var holder = Guid.NewGuid().ToString();
        var pair = $"signin-fail:{address.Trim().ToLowerInvariant()}:{ip}";
        var account = $"signin-fail:{address.Trim().ToLowerInvariant()}";
        lock (_places)
        {
            if (ipKey is not null && !TryTake(ipKey, holder, 30))
                return new Admission(new TooManyAttempts(60), holder, pair, account);
            if (!TryTake(pair, holder, PairLimit))
                return new Admission(new TooManyAttempts(RetryAfterSeconds), holder, pair, account);
            if (!TryTake(account, holder, AddressLimit))
            {
                GiveBack(pair, holder);
                return new Admission(new TooManyAttempts(RetryAfterSeconds), holder, pair, account);
            }

            return new Admission(null, holder, pair, account);
        }
    }

    private bool TryTake(string key, string holder, int limit)
    {
        lock (_places)
        {
            if (!_places.TryGetValue(key, out var holders))
                _places[key] = holders = [];
            if (holders.Contains(holder)) return true;
            if (holders.Count >= limit) return false;
            holders.Add(holder);
            return true;
        }
    }

    private void GiveBack(string key, string holder)
    {
        if (_places.TryGetValue(key, out var holders))
            holders.Remove(holder);
    }
}

/// <summary>The plan's PasswordHashingGate: places for hashing and a queue; null — the queue is full.</summary>
public sealed class PasswordHashingGate(int places)
{
    private int _inside;

    public int Inside => _inside;

    public ValueTask<IDisposable?> EnterAsync(CancellationToken ct)
    {
        if (Interlocked.Increment(ref _inside) > places)
        {
            Interlocked.Decrement(ref _inside);
            return ValueTask.FromResult<IDisposable?>(null);
        }

        return ValueTask.FromResult<IDisposable?>(new Lease(this));
    }

    private sealed class Lease(PasswordHashingGate gate) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
                Interlocked.Decrement(ref gate._inside);
        }
    }
}

/// <summary>
/// A sign-in attempt between the steps: settled by the step after the command, or — when the command threw and the step
/// after never ran — as "not done" when the response is disposed. The recipe for "give back what CheckAsync took".
/// </summary>
public sealed class Attempt(AttemptGuard guard, Admission admission) : IAsyncDisposable
{
    private int _settled;

    public async Task SettleAsync(PasswordCheck check, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _settled, 1) == 0)
            await guard.SettleAsync(admission, check, ct);
    }

    public ValueTask DisposeAsync() => new(SettleAsync(PasswordCheck.NotDone, CancellationToken.None));
}

/// <summary>What the steps of the six endpoints share: no base class, two helpers.</summary>
public static class Limits
{
    public static string ClientAddress(this HttpContext http) =>
        http.Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>The refusal of a limit, with the <c>Retry-After</c> header.</summary>
    public static AppResult Refuse(this HttpContext http, TooManyAttempts refusal)
    {
        http.Response.Headers.RetryAfter = refusal.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return refusal;
    }

    /// <summary>A place in the hashing queue for the whole request, given back when the response is done.</summary>
    public static async Task<AppResult> EnterHashingAsync(this HttpContext http, PasswordHashingGate gate, CancellationToken ct)
    {
        var lease = await gate.EnterAsync(ct);
        if (lease is null) return http.Refuse(new TooManyAttempts(1));
        http.Response.RegisterForDispose(lease);
        return AppResult.Ok;
    }
}

// ── The six endpoints ───────────────────────────────────────────────────────────

public sealed class RegisterEndpoint : CommandEndpoint<RegisterUserCommand>
{
    public override void Configure()
    {
        Post("/auth/register");
        AllowAnonymous();
    }

    protected override async Task<AppResult> CheckAsync(RegisterUserCommand command, CancellationToken ct)
    {
        if (await Resolve<AttemptGuard>().AdmitRegistrationAsync(HttpContext.ClientAddress(), ct) is { } refusal)
            return HttpContext.Refuse(refusal);
        return await HttpContext.EnterHashingAsync(Resolve<PasswordHashingGate>(), ct);
    }
}

public sealed class LoginEndpoint : CommandEndpoint<SignInCommand, TokenPair>
{
    private Attempt? _attempt;

    public override void Configure()
    {
        Post("/auth/login");
        AllowAnonymous();
    }

    protected override async Task<AppResult> CheckAsync(SignInCommand command, CancellationToken ct)
    {
        var guard = Resolve<AttemptGuard>();
        var admission = await guard.AdmitSignInAsync(command.Email, HttpContext.ClientAddress(), ct);
        if (admission.Refusal is { } refusal)
            return HttpContext.Refuse(refusal);

        _attempt = new Attempt(guard, admission);
        HttpContext.Response.RegisterForDisposeAsync(_attempt);   // the command throws: the places go back
        return await HttpContext.EnterHashingAsync(Resolve<PasswordHashingGate>(), ct);
    }

    protected override Task AfterAsync(SignInCommand command, AppResult<TokenPair> result, CancellationToken ct) =>
        _attempt!.SettleAsync(
            result.IsSuccess ? PasswordCheck.Right : result.FirstError.Inner switch
            {
                EmailIsNotConfirmed => PasswordCheck.Right,
                CredentialsAreWrong => PasswordCheck.Wrong,
                _ => PasswordCheck.NotDone,
            },
            ct);
}

public sealed class ResendConfirmationEndpoint : CommandEndpoint<RequestEmailConfirmationCommand>
{
    public override void Configure()
    {
        Post("/auth/resend-confirmation");
        AllowAnonymous();
    }

    protected override async Task<AppResult> CheckAsync(RequestEmailConfirmationCommand command, CancellationToken ct) =>
        await Resolve<AttemptGuard>().AdmitEmailRequestAsync(HttpContext.ClientAddress(), ct) is { } refusal
            ? HttpContext.Refuse(refusal)
            : AppResult.Ok;
}

public sealed class ForgotPasswordEndpoint : CommandEndpoint<RequestPasswordResetCommand>
{
    public override void Configure()
    {
        Post("/auth/forgot-password");
        AllowAnonymous();
    }

    protected override async Task<AppResult> CheckAsync(RequestPasswordResetCommand command, CancellationToken ct) =>
        await Resolve<AttemptGuard>().AdmitEmailRequestAsync(HttpContext.ClientAddress(), ct) is { } refusal
            ? HttpContext.Refuse(refusal)
            : AppResult.Ok;
}

public sealed class ResetPasswordEndpoint : CommandEndpoint<ResetPasswordCommand>
{
    public override void Configure()
    {
        Post("/auth/reset-password");
        AllowAnonymous();
    }

    protected override Task<AppResult> CheckAsync(ResetPasswordCommand command, CancellationToken ct) =>
        HttpContext.EnterHashingAsync(Resolve<PasswordHashingGate>(), ct);
}

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed class ChangePasswordEndpoint : MappedCommandEndpoint<ChangePasswordRequest, ChangePasswordCommand>
{
    private Attempt? _attempt;

    public override void Configure()
    {
        Post("/auth/change-password");
        AllowAnonymous();   // the real service reads the access token; here the test signs the caller in by headers
    }

    protected override ChangePasswordCommand ToCommand(ChangePasswordRequest request) =>
        new(new Caller(Guid.Parse(User.FindFirstValue("sub")!), Guid.Parse(User.FindFirstValue("sid")!), int.Parse(User.FindFirstValue("gen")!)),
            request.CurrentPassword, request.NewPassword);

    protected override async Task<AppResult> CheckAsync(ChangePasswordCommand command, CancellationToken ct)
    {
        var guard = Resolve<AttemptGuard>();
        var admission = await guard.AdmitPasswordCheckAsync(User.FindFirstValue("email")!, HttpContext.ClientAddress(), ct);
        if (admission.Refusal is { } refusal)
            return HttpContext.Refuse(refusal);

        _attempt = new Attempt(guard, admission);
        HttpContext.Response.RegisterForDisposeAsync(_attempt);
        return await HttpContext.EnterHashingAsync(Resolve<PasswordHashingGate>(), ct);
    }

    protected override Task AfterAsync(ChangePasswordCommand command, AppResult result, CancellationToken ct) =>
        _attempt!.SettleAsync(
            result.IsSuccess ? PasswordCheck.Right
            : result.FirstError.Inner is CurrentPasswordIsWrong ? PasswordCheck.Wrong
            : PasswordCheck.NotDone,
            ct);
}

// ── refresh (Tasks 8 and 15): a command with an outcome ─────────────────────────

/// <summary>Reuse of an old token ends the session — a change to commit — and is answered as a refusal.</summary>
public abstract record RefreshOutcome : Outcome
{
    public sealed record Refreshed(TokenPair Tokens) : RefreshOutcome;

    public sealed record ReuseDetected : RefreshOutcome;
}

public sealed record RefreshSessionCommand(string RefreshToken) : App.ICommand<RefreshOutcome>;

public sealed record RefreshTokenReuseDetected() : Error("identity.refresh-token-reuse.unauthorized", "The refresh token was used before.");

public sealed class RefreshEndpoint : CommandEndpoint<RefreshSessionCommand, RefreshOutcome, TokenPair>
{
    public override void Configure()
    {
        Post("/auth/refresh");
        AllowAnonymous();
    }

    protected override AppResult<TokenPair> Answer(RefreshOutcome outcome) => outcome switch
    {
        RefreshOutcome.Refreshed refreshed => refreshed.Tokens,
        RefreshOutcome.ReuseDetected => new RefreshTokenReuseDetected(),
        _ => throw Outcome.Unanswered(outcome),
    };
}
