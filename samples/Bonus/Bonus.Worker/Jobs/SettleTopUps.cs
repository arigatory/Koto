using Bonus.Application.TopUps;
using Bonus.Domain.TopUps;
using Bonus.Worker.Partner;
using Koto.Application;
using Koto.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Jobs;

/// <summary>
/// The guarantee of a top-up: every one that waits for the partner gets its step, whatever became of its message.
/// The job applies the deadline, from the time the top-up was requested.
/// </summary>
public sealed class SettleTopUps(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ScheduledJobBase> logger)
    : BatchJobBase<WaitingTopUp>(logger)
{
    public override string JobId => "bonus.settle-top-ups";

    protected override async Task<IReadOnlyList<WaitingTopUp>> FetchBatchAsync(WaitingTopUp? after, int batchSize, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        // Nothing waits in silence: once a run, one line for a person about everything that waits past the deadline.
        if (after is null)
        {
            var overdue = await dispatcher.QueryAsync(new CountOverdueTopUpsQuery(), ct);
            if (overdue is { IsSuccess: true, Value: > 0 })
                Logger.LogError("{Count} top-ups have waited for the partner past the deadline", overdue.Value);
        }

        var waiting = await dispatcher.QueryAsync(new FindWaitingTopUpsQuery(after?.TopUpId, batchSize), ct);
        return waiting.IsSuccess ? waiting.Value : [];
    }

    protected override async Task ProcessItemAsync(WaitingTopUp waiting, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();   // one scope per command
        var partner = scope.ServiceProvider.GetRequiredService<IPartnerProgramme>();

        #region snippet:saga-kind-hold
        ICommand? command = waiting switch
        {
            { ReleasePending: true } => await partner.ReleaseStepAsync(waiting.TopUpId, ct),

            // A hold gave the member nothing: the deadline refuses at once, and the release is repeated until confirmed.
            _ when TopUp.DeadlineHasPassed(waiting.RequestedAt, clock.GetUtcNow()) => new ExpireTopUpCommand(waiting.TopUpId),

            _ => await partner.HoldStepAsync(waiting.TopUpId, waiting.AccountId, waiting.Points, ct),
        };
        #endregion

        if (command is null) return;   // unknown: the next run asks again

        var recorded = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command, ct);
        if (recorded.IsFailure)
            throw new InvalidOperationException($"{command} was refused: {recorded.FirstError.Code}. The next run makes the step again.");
    }
}
