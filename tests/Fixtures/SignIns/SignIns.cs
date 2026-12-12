using Koto.Api.AspNetCore;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;

namespace SignIns;

// ── Domain ──────────────────────────────────────────────────────────────────────

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value);

/// <summary>What a sign-in ends with. Each ending commits: a wrong password still counts the attempt.</summary>
public abstract record SignInOutcome : Outcome;

public sealed record SignedIn(AccountId Account) : SignInOutcome;

public sealed record WrongPassword(int AttemptsLeft) : SignInOutcome;

public sealed record AccountIsLocked() : Error("signins.account.locked", "The account is locked.");

public sealed record WrongCredentials(int AttemptsLeft) : Error("signins.credentials.wrong", "The email or the password is wrong.");

public sealed record TooManySignInAttempts() : Error("signins.sign-in.rate-limited", "Too many attempts. Try later.");

/// <summary>Someone who signs in.</summary>
public sealed class Account : AggregateRoot<AccountId>
{
    /// <summary>The account locks after this many wrong passwords in a row.</summary>
    public const int MaxWrongPasswords = 5;

    private Account(AccountId id, string password) : base(id) => Password = password;

    public string Password { get; }

    public int WrongPasswords { get; private set; }

    public static Account Open(string password) => new(new AccountId(Guid.NewGuid()), password);

    public Result<SignInOutcome> SignIn(string password)
    {
        if (WrongPasswords >= MaxWrongPasswords) return new AccountIsLocked();
        if (password == Password)
        {
            WrongPasswords = 0;
            return new SignedIn(Id);
        }

        WrongPasswords++;
        return new WrongPassword(MaxWrongPasswords - WrongPasswords);
    }
}

// ── Application ─────────────────────────────────────────────────────────────────

public sealed record AccountNotFound(Guid Id) : Error("signins.account.not-found", "No such account.");

public interface IAccounts : IRepository<Account, AccountId>;

/// <summary>Signs in with a password.</summary>
public sealed record SignInCommand(Guid Account, string Password) : ICommand<SignInOutcome>;

public sealed class SignInHandler(IAccounts accounts) : ICommandHandler<SignInCommand, SignInOutcome>
{
    public async Task<AppResult<SignInOutcome>> HandleAsync(SignInCommand command, CancellationToken ct = default)
    {
        var account = await accounts.GetByIdAsync(new AccountId(command.Account), ct);
        if (account is null) return new AccountNotFound(command.Account);
        return account.SignIn(command.Password);
    }
}

/// <summary>Signs in on a kiosk: the same rule, answered by a Minimal API route.</summary>
public sealed record SignInAtKioskCommand(Guid Account, string Password) : ICommand<SignInOutcome>;

public sealed class SignInAtKioskHandler(IAccounts accounts) : ICommandHandler<SignInAtKioskCommand, SignInOutcome>
{
    public async Task<AppResult<SignInOutcome>> HandleAsync(SignInAtKioskCommand command, CancellationToken ct = default)
    {
        var account = await accounts.GetByIdAsync(new AccountId(command.Account), ct);
        if (account is null) return new AccountNotFound(command.Account);
        return account.SignIn(command.Password);
    }
}

// ── API ─────────────────────────────────────────────────────────────────────────

public sealed record SessionDto(Guid Account);

public sealed class SignInEndpoint : CommandEndpoint<SignInCommand, SignInOutcome, SessionDto>
{
    public override void Configure() => Post("/sign-in");

    protected override Task<AppResult> CheckAsync(SignInCommand command, CancellationToken ct) =>
        Task.FromResult<AppResult>(HttpContext.Request.Headers.ContainsKey("X-Flood") ? new TooManySignInAttempts() : AppResult.Ok);

    protected override AppResult<SessionDto> Answer(SignInOutcome outcome) => outcome switch
    {
        SignedIn signedIn => new SessionDto(signedIn.Account.Value),
        WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}

public static class KioskRoutes
{
    public static Task<IResult> SignInAsync(SignInAtKioskCommand command, ICqrsDispatcher dispatcher, HttpContext http, CancellationToken ct) =>
        dispatcher.SendAsync(command, ct).ToHttpResultAsync(http, answer: Answer);

    private static AppResult<NoBody> Answer(SignInOutcome outcome) => outcome switch
    {
        SignedIn => NoBody.Value,
        WrongPassword => new WrongCredentials(0),
        _ => throw Outcome.Unanswered(outcome),
    };
}
