using Bonus.Domain.Accounts;

namespace Bonus.Application.Accounts;

using Koto.Application;

public sealed record OpenAccountCommand(Guid AccountId, int WelcomePoints) : ICommand;

public sealed class OpenAccountHandler(IAccountRepository accounts) : ICommandHandler<OpenAccountCommand>
{
    public Task<AppResult> HandleAsync(OpenAccountCommand command, CancellationToken ct = default) =>
        Task.FromResult(Open(command));

    private AppResult Open(OpenAccountCommand command)
    {
        var points = Points.Create(command.WelcomePoints);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.WelcomePoints));

        accounts.Add(Account.Open(new AccountId(command.AccountId), points.Value));
        return AppResult.Ok;
    }
}
