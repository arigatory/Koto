using System.Diagnostics;
using Bonus.Application.Transfers;
using Bonus.Worker.Storage;
using Koto.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bonus.Worker.Load;

/// <summary>
/// The client of the transfer acceptance (load/transfer-*.sh): a series of transfers whose ids and data depend only on
/// their number, so a second run repeats exactly the requests of the first. Every answer must be a success, and the
/// database must hold each transfer once. With <c>--twice</c> most copies must have been in flight together. Run it over accounts fresh from <c>setup</c>. Exit code 1 on any difference.
/// </summary>
public static class TransferAcceptance
{
    // Every account sends count / 20 transfers of at most 3 points out of its 1,000 (see Request).
    private const int MaxCount = 6000;

    public static async Task RunAsync(IHost host, string[] args)
    {
        var count = Arg(args, "count", 2000);
        if (count is < 1 or > MaxCount)
        {
            Console.WriteLine($"--count must be from 1 to {MaxCount}: a longer series is refused for a lack of points");
            Environment.ExitCode = 2;
            return;
        }

        var copies = args.Contains("--twice") ? 2 : 1;
        var series = Enumerable.Range(0, count).Select(Request).ToList();
        var failures = 0;
        var answered = 0;
        var overlapped = 0;   // requests whose two copies were in flight at the same time

        await host.StartAsync();
        Console.WriteLine($"BEFORE {await Read(host, db => db.Transfers.CountAsync())}");

        await Parallel.ForEachAsync(series, new ParallelOptions { MaxDegreeOfParallelism = Arg(args, "concurrency", 10) }, async (request, _) =>
        {
            var sent = await Task.WhenAll(Enumerable.Range(0, copies).Select(_ => Task.Run(async () =>
            {
                var from = Stopwatch.GetTimestamp();
                var answer = await Send(host, request);
                return (Answer: answer, From: from, To: Stopwatch.GetTimestamp());
            })));
            if (copies > 1 && sent.Max(copy => copy.From) < sent.Min(copy => copy.To)) Interlocked.Increment(ref overlapped);
            foreach (var answer in sent.Select(copy => copy.Answer).Where(answer => answer != "ok"))
            {
                if (Interlocked.Increment(ref failures) <= 10) Console.WriteLine($"MISMATCH {request.TransferId}: answered {answer}");
            }

            var done = Interlocked.Increment(ref answered);
            if (done % 100 == 0) Console.WriteLine($"PROGRESS {done}");
        });

        var transfers = await Read(host, db => db.Transfers.AsNoTracking().ToListAsync());
        if (transfers.Count != count) Mismatch($"{transfers.Count} transfers stored for {count} ids");

        // Each account must have moved exactly what the series says, once.
        var balances = (await Read(host, db => db.Accounts.AsNoTracking().ToListAsync())).ToDictionary(a => a.Id.Value, a => a.Balance);
        for (var n = 0; n < TestAccounts.Count; n++)
        {
            var id = TestAccounts.Id(n);
            var expected = TestAccounts.WelcomePoints - series.Where(t => t.From == id).Sum(t => t.Points)
                           + series.Where(t => t.To == id).Sum(t => t.Points);
            if (balances.GetValueOrDefault(id) != expected) Mismatch($"account {n} holds {balances.GetValueOrDefault(id)}, expected {expected}");
        }

        var sum = balances.Values.Sum();
        if (sum != TestAccounts.Count * TestAccounts.WelcomePoints) Mismatch($"the sum of balances is {sum}");

        // Copies that ran one after the other would prove nothing about two at once.
        if (copies > 1)
        {
            Console.WriteLine($"OVERLAPPED {overlapped} of {count}");
            if (overlapped <= count / 2) Mismatch("most copies did not run at the same time");
        }

        Console.WriteLine($"SERIES-DONE requests={count * copies} transfers={transfers.Count} sum={sum} mismatches={failures}");
        Environment.ExitCode = failures == 0 ? 0 : 1;
        await host.StopAsync();

        void Mismatch(string what)
        {
            failures++;
            Console.WriteLine($"MISMATCH {what}");
        }
    }

    // Every account sends the same number of transfers of at most 3 points: no transfer of a series of up to
    // 6,000 can be refused for a lack of points, in any order.
    private static TransferPointsCommand Request(int i)
    {
        var from = i % TestAccounts.Count;
        var to = (from + 1 + i % (TestAccounts.Count - 1)) % TestAccounts.Count;
        return new(new Guid($"7a000000-0000-0000-0000-{i:D12}"), TestAccounts.Id(from), TestAccounts.Id(to), 1 + i % 3);
    }

    private static async Task<string> Send(IHost host, TransferPointsCommand request)
    {
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(request);
            return result.IsSuccess ? "ok" : result.FirstError.Code;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    private static async Task<T> Read<T>(IHost host, Func<BonusDb, Task<T>> query)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<BonusDb>());
    }

    private static int Arg(string[] args, string name, int fallback) =>
        args.SkipWhile(a => a != "--" + name).Skip(1).Select(int.Parse).DefaultIfEmpty(fallback).First();
}
