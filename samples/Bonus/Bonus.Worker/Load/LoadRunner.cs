using System.Collections.Concurrent;
using System.Diagnostics;
using Bonus.Application.Accounts;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bonus.Worker.Load;

public sealed record LoadPlan(int Transfers, int Concurrency, int Withdrawals, int RepeatEvery, bool FreezeLast, int PaceMs = 0);

/// <summary>The caller of the probe: sends transfers and withdrawals, one scope per command.</summary>
public sealed class LoadRunner(IServiceScopeFactory scopes, LoadPlan plan) : BackgroundService
{
    private readonly ConcurrentDictionary<string, int> _outcomes = new();

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stop);
        if (plan.FreezeLast) Count("freeze", await Send(new FreezeAccountCommand(TestAccounts.Id(TestAccounts.Count - 1)), stop));

        var watch = Stopwatch.StartNew();
        var random = plan.PaceMs > 0 ? new Random() : new Random(42);
        var work = Enumerable.Range(0, plan.Transfers).Select(i =>
        {
            int from = random.Next(TestAccounts.Count), to = random.Next(TestAccounts.Count - 1);
            if (to >= from) to++;
            return new TransferPointsCommand(Guid.NewGuid(), TestAccounts.Id(from), TestAccounts.Id(to), random.Next(1, 60));
        }).ToList();

        await Parallel.ForEachAsync(work.Select((c, i) => (c, i)), new ParallelOptions { MaxDegreeOfParallelism = plan.Concurrency, CancellationToken = stop },
            async (item, ct) =>
            {
                if (plan.RepeatEvery > 0 && item.i % plan.RepeatEvery == 0)
                {
                    var both = await Task.WhenAll(Send(item.c, ct), Send(item.c, ct));   // the same transfer twice at once
                    Count("transfer-twice-at-once", both[0]);
                    Count("transfer-twice-at-once", both[1]);
                    return;
                }
                var result = await Send(item.c, ct);
                Count("transfer", result);
                if (plan.RepeatEvery > 0 && item.i % plan.RepeatEvery == 1) Count("transfer-repeat-after", await Send(item.c, ct));
            });
        var transfersTook = watch.Elapsed;
        Console.WriteLine($"LOAD transfers={plan.Transfers} concurrency={plan.Concurrency} took={transfersTook.TotalSeconds:F1}s " +
                          $"rate={plan.Transfers / transfersTook.TotalSeconds:F0}/s");

        var withdrawals = Enumerable.Range(0, plan.Withdrawals).Select(i =>
            new WithdrawPointsCommand(Guid.NewGuid(), TestAccounts.Id(random.Next(TestAccounts.Count - 1)), random.Next(1, 30))).ToList();
        await Parallel.ForEachAsync(withdrawals, new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = stop },
            async (command, ct) =>
            {
                if (plan.PaceMs > 0) await Task.Delay(plan.PaceMs, ct);
                var result = await Send(command, ct);
                Count("withdraw", result);
                if (result.IsSuccess) Console.WriteLine($"WITHDRAWAL {command.WithdrawalId}");
            });

        foreach (var (k, v) in _outcomes.OrderBy(p => p.Key)) Console.WriteLine($"OUTCOME {k} {v}");
        Console.WriteLine("LOAD-DONE");
    }

    private async Task<AppResult> Send(ICommand command, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _outcomes.AddOrUpdate("exception:" + e.GetType().Name, 1, (_, n) => n + 1);
            Console.WriteLine($"EXCEPTION {e.GetType().Name}: {e.Message}");
            throw;
        }
    }

    private void Count(string kind, AppResult result) =>
        _outcomes.AddOrUpdate($"{kind}:{(result.IsSuccess ? "ok" : result.FirstError.Code)}", 1, (_, n) => n + 1);
}
