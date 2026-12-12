using Bonus.Application.Withdrawals;
using Koto.Application;
using Koto.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Jobs;

/// <summary>Refuses every withdrawal the partner has not answered within the deadline — also those whose message died.</summary>
public sealed class CloseOverdueWithdrawals(IServiceScopeFactory scopes, ILogger<ScheduledJobBase> logger)
    : BatchJobBase<OverdueWithdrawal>(logger)
{
    public const string DeadlinePassed = "bonus.withdrawal.deadline-passed";

    public override string JobId => "bonus.close-overdue-withdrawals";

    protected override async Task<IReadOnlyList<OverdueWithdrawal>> FetchBatchAsync(OverdueWithdrawal? after, int batchSize, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var found = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .QueryAsync(new FindOverdueWithdrawalsQuery(after?.RequestedAt, batchSize), ct);
        return found.IsSuccess ? found.Value : [];
    }

    protected override async Task ProcessItemAsync(OverdueWithdrawal overdue, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var refused = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new RefuseWithdrawalCommand(overdue.WithdrawalId, overdue.AccountId, DeadlinePassed), ct);
        Console.WriteLine($"DEADLINE {overdue.WithdrawalId}: {(refused.IsSuccess ? "refused" : refused.FirstError.Code)}");
    }
}
