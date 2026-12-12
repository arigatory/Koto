using Bonus.Application.TopUps;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Withdrawals;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bonus.Worker.Load;

/// <param name="Reward">What the withdrawals turn into: miles (the partner can cancel), gift-card (it cannot) or mixed.</param>
public sealed record SagaPlan(int Withdrawals, int TopUps, string Reward);

/// <summary>
/// The client of the saga acceptance (load/w5.sh, load/w6.sh): it sends the intents — withdrawals and top-ups — from
/// inside the worker, one scope per command, and the worker goes on serving. Every intent is answered at once.
/// </summary>
public sealed class SagaAcceptance(IServiceScopeFactory scopes, SagaPlan plan) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var random = new Random(42);
        Guid Account() => TestAccounts.Id(random.Next(TestAccounts.Count));
        Reward Reward(int n) => plan.Reward switch
        {
            "miles" => Domain.Withdrawals.Reward.Miles,
            "gift-card" => Domain.Withdrawals.Reward.GiftCard,
            _ => n % 2 == 0 ? Domain.Withdrawals.Reward.Miles : Domain.Withdrawals.Reward.GiftCard,
        };
        var intents = Enumerable.Range(0, plan.Withdrawals)
            .Select(n => (ICommandBase)new WithdrawPointsCommand(Guid.NewGuid(), Account(), random.Next(1, 30), Reward(n)))
            .Concat(Enumerable.Range(0, plan.TopUps).Select(_ => (ICommandBase)new TopUpPointsCommand(Guid.NewGuid(), Account(), random.Next(1, 30))))
            .ToList();

        var refused = 0;
        await Parallel.ForEachAsync(intents, new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = stop }, async (intent, ct) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            var errors = intent is WithdrawPointsCommand withdraw
                ? (await dispatcher.SendAsync(withdraw, ct)).Errors
                : (await dispatcher.SendAsync((TopUpPointsCommand)intent, ct)).Errors;
            if (errors.Count > 0 && Interlocked.Increment(ref refused) <= 10) Console.WriteLine($"REFUSED {intent}: {errors[0].Code}");
        });

        Console.WriteLine($"INTENTS-SENT {intents.Count} refused {refused}");
    }
}
