using Bonus.Application.Withdrawals;
using Bonus.Domain.Withdrawals;
using Bonus.Worker.Partner;
using Koto.Application;
using Koto.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Jobs;

#region snippet:saga-job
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

        #region snippet:saga-kinds-of-credit
        var command = waiting.Status switch
        {
            WithdrawalStatus.Cancelling => await partner.CancelStepAsync(waiting.WithdrawalId, waiting.AccountId, ct),

            // A credit the partner can cancel: the deadline starts the cancellation. Nothing comes back yet.
            _ when overdue && Withdrawal.CanBeCancelled(waiting.Reward) => new StartCancellingCommand(waiting.WithdrawalId),

            // Before the deadline, and after it for a credit the partner cannot cancel: ask under the same key for as
            // long as it takes. Returning the points without knowing would give them twice.
            _ => await partner.CreditStepAsync(waiting.WithdrawalId, waiting.AccountId, waiting.Points, waiting.Reward, ct),
        };
        #endregion

        if (command is null) return;   // unknown: the next run asks again

        var recorded = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command, ct);
        if (recorded.IsFailure)
            throw new InvalidOperationException($"{command} was refused: {recorded.FirstError.Code}. The next run makes the step again.");
    }
}
#endregion
