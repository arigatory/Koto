using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Koto.Messaging.Wolverine.Publishing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wallets;
using Wolverine;
using Xunit.Abstractions;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.EventRoad;

/// <summary>What left the service: every CoinsTransferred the outbox delivered, by transfer. Included by name only.</summary>
public static class CoinsTransferredSubscriber
{
    public static readonly ConcurrentDictionary<Guid, int> Delivered = new();

    public static void Handle(CoinsTransferred transferred) =>
        Delivered.AddOrUpdate(transferred.TransferId, 1, (_, n) => n + 1);
}

/// <summary>A domain event handler that sends a command: forbidden (ADR-040, owner's decision 4).</summary>
public sealed class FreezesTheSenderByCommand(ICqrsDispatcher dispatcher) : IDomainEventHandler<CoinsSent>
{
    public async Task<AppResult> HandleAsync(CoinsSent sent, CancellationToken ct) =>
        await dispatcher.SendAsync(new FreezeWallet(sent.From), ct);
}

/// <summary>
/// ADR-040 §6 on Postgres: a transfer debits the sender and raises CoinsSent; <see cref="CreditTheRecipient"/> credits
/// the recipient in the same transaction (a refusal refuses the transfer), the recipient raises CoinsReceived, and
/// <see cref="AnnounceTheTransfer"/> publishes CoinsTransferred, which leaves with the commit.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class DomainEventsInTheCommandTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    internal const int StartingBalance = 1000;

    private static async Task<IHost> StartAsync(string connectionString, Action<IServiceCollection>? extra = null) =>
        await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(connectionString);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(CreditTheRecipient).Assembly);
                opts.Discovery.IncludeType(typeof(CoinsTransferredSubscriber));
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<WalletDb>(o => o.UseNpgsql(connectionString));
                services.AddKotoWolverine();
                services.AddKotoApplication(o => o.AddTransactionBehavior(maxAttempts: 20), typeof(SendCoins).Assembly);
                extra?.Invoke(services);
            })
            .StartAsync();

    private Task<(IHost Host, string ConnectionString)> StartFreshAsync(Action<IServiceCollection>? extra = null) =>
        StartFreshAsync(postgres, extra);

    internal static async Task<(IHost Host, string ConnectionString)> StartFreshAsync(
        OutboxPostgres postgres, Action<IServiceCollection>? extra = null)
    {
        var connectionString = await postgres.CreateDatabaseAsync("road_" + Guid.NewGuid().ToString("N")[..8]);
        var host = await StartAsync(connectionString, extra);
        await using var scope = host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WalletDb>().Database;
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
        return (host, connectionString);
    }

    internal static async Task<AppResult> SendAsync(IHost host, ICommand command)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    internal static async Task<List<WalletId>> OpenWalletsAsync(IHost host, int count)
    {
        var wallets = Enumerable.Range(0, count).Select(_ => WalletId.New()).ToList();
        foreach (var wallet in wallets)
            (await SendAsync(host, new OpenWallet(wallet, StartingBalance))).IsSuccess.Should().BeTrue();
        return wallets;
    }

    internal static async Task<long> TotalAsync(string connectionString, IEnumerable<WalletId> wallets)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT coalesce(sum("Balance"), 0) FROM "Wallets" WHERE "Id" = ANY($1)""", connection);
        command.Parameters.AddWithValue(wallets.Select(w => w.Value).ToArray());
        return (long)(await command.ExecuteScalarAsync())!;
    }

    internal static Task<long> BalanceAsync(string connectionString, WalletId wallet) => TotalAsync(connectionString, [wallet]);

    internal static async Task<long> DeadLettersAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var find = new NpgsqlCommand(
            "SELECT table_schema FROM information_schema.tables WHERE table_name = 'wolverine_dead_letters'", connection);
        var schema = (string)(await find.ExecuteScalarAsync())!;
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{schema}\".wolverine_dead_letters", connection);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    internal static async Task SettleAsync(IReadOnlyCollection<TransferId> transfers, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !transfers.All(t => CoinsTransferredSubscriber.Delivered.ContainsKey(t.Value)))
            await Task.Delay(200);
        await Task.Delay(TimeSpan.FromSeconds(2)); // a second copy would show up by now
    }

    // §6.1: a refusal of the handler refuses the whole command.
    [Fact]
    public async Task A_refusal_of_the_handler_rolls_the_whole_command_back()
    {
        var (host, db) = await StartFreshAsync();
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, 2);
        (await SendAsync(host, new FreezeWallet(wallets[1]))).IsSuccess.Should().BeTrue();
        var transfer = TransferId.New();

        var result = await SendAsync(host, new SendCoins(transfer, wallets[0], wallets[1], 10));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("wallets.wallet.frozen");
        (await BalanceAsync(db, wallets[0])).Should().Be(StartingBalance, "the sender's debit rolled back with the refusal");
        (await BalanceAsync(db, wallets[1])).Should().Be(StartingBalance);
        await SettleAsync([], TimeSpan.Zero);
        CoinsTransferredSubscriber.Delivered.Should().NotContainKey(transfer.Value);
        await host.StopAsync();
    }

    // §6.2: an exception of the handler reaches the caller, nothing is saved.
    [Fact]
    public async Task An_exception_of_the_handler_reaches_the_caller_and_nothing_is_saved()
    {
        var (host, db) = await StartFreshAsync();
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, 2);
        var transfer = TransferId.New();
        Probe.Throw[transfer] = true;

        var send = () => SendAsync(host, new SendCoins(transfer, wallets[0], wallets[1], 10));

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("The handler broke.");
        (await TotalAsync(db, wallets)).Should().Be(2 * StartingBalance);
        (await BalanceAsync(db, wallets[0])).Should().Be(StartingBalance);
        await SettleAsync([], TimeSpan.Zero);
        CoinsTransferredSubscriber.Delivered.Should().NotContainKey(transfer.Value);
        await host.StopAsync();
    }

    // §6.6: the handler sees the change of the command in its own query.
    [Fact]
    public async Task The_handler_sees_the_change_of_the_command_in_a_query()
    {
        var (host, _) = await StartFreshAsync();
        using var __ = host;
        var wallets = await OpenWalletsAsync(host, 2);
        var transfer = TransferId.New();

        (await SendAsync(host, new SendCoins(transfer, wallets[0], wallets[1], 7))).IsSuccess.Should().BeTrue();

        Probe.SenderBalanceSeen[transfer].Should().Be(StartingBalance - 7);
        await host.StopAsync();
    }

    // §6.7: a direct commit outside the dispatcher hands the events to their handlers the same way.
    [Fact]
    public async Task A_direct_commit_handles_the_events_the_same_way()
    {
        var (host, db) = await StartFreshAsync();
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, 2);
        var transfer = TransferId.New();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Wallet, WalletId>>();
            var sender = (await repository.GetByIdAsync(wallets[0]))!;
            sender.Send(transfer, wallets[1], Coins.Create(5).Value, DateTimeOffset.UtcNow).IsSuccess.Should().BeTrue();
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        (await BalanceAsync(db, wallets[0])).Should().Be(StartingBalance - 5);
        (await BalanceAsync(db, wallets[1])).Should().Be(StartingBalance + 5);
        await SettleAsync([transfer], TimeSpan.FromSeconds(20));
        CoinsTransferredSubscriber.Delivered[transfer.Value].Should().Be(1);
        await host.StopAsync();
    }

    // §6.8: domain events need no Wolverine; an integration event without an outbox still fails with a clear text.
    [Fact]
    public async Task A_service_without_wolverine_handles_domain_events_and_refuses_to_lose_an_integration_event()
    {
        var db = await postgres.CreateDatabaseAsync("plain_" + Guid.NewGuid().ToString("N")[..8]);
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddKotoEFCoreWithoutOutbox<WalletDb>(o => o.UseNpgsql(db));
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(SendCoins).Assembly);
                // The publisher hands events to the unit of work, which has no outbox to carry them.
                services.AddScoped<IIntegrationEventPublisher, WolverineIntegrationEventPublisher>();
            })
            .StartAsync();
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WalletDb>().Database.EnsureCreatedAsync();
        var wallets = await OpenWalletsAsync(host, 3);
        (await SendAsync(host, new FreezeWallet(wallets[2]))).IsSuccess.Should().BeTrue();

        var refused = await SendAsync(host, new SendCoins(TransferId.New(), wallets[0], wallets[2], 5));
        refused.FirstError.Code.Should().Be("wallets.wallet.frozen", "CreditTheRecipient ran without Wolverine");

        var transfer = TransferId.New();
        var announced = () => SendAsync(host, new SendCoins(transfer, wallets[0], wallets[1], 5));
        (await announced.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("CoinsTransferred").And.Contain("no Wolverine outbox");
        Probe.SenderBalanceSeen.Should().ContainKey(transfer, "the handlers ran before the commit refused");
        (await TotalAsync(db, wallets)).Should().Be(3 * StartingBalance);
        (await BalanceAsync(db, wallets[0])).Should().Be(StartingBalance);
        await host.StopAsync();
    }

    // Owner's decision 4: a domain event handler never sends a command.
    [Fact]
    public async Task A_command_sent_from_a_domain_event_handler_is_refused_at_run_time()
    {
        var (host, db) = await StartFreshAsync(services =>
            services.AddTransient<IDomainEventHandler<CoinsSent>, FreezesTheSenderByCommand>());
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, 2);

        var send = () => SendAsync(host, new SendCoins(TransferId.New(), wallets[0], wallets[1], 5));

        (await send.Should().ThrowAsync<NestedCommandException>())
            .Which.Message.Should().Contain("FreezeWallet").And.Contain("FreezesTheSenderByCommand");
        (await TotalAsync(db, wallets)).Should().Be(2 * StartingBalance);
        (await BalanceAsync(db, wallets[0])).Should().Be(StartingBalance);
        await host.StopAsync();
    }
}

/// <summary>
/// ADR-040 §6.3–6.5 under load, in a class of its own so that xUnit runs it next to the other tests of the road
/// instead of after them. The helpers are those of <see cref="DomainEventsInTheCommandTests"/>.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class ParallelTransfersTests(OutboxPostgres postgres, ITestOutputHelper output) : IClassFixture<OutboxPostgres>
{
    private const int WalletCount = 40;
    private const int StartingBalance = DomainEventsInTheCommandTests.StartingBalance;

    private static Task<AppResult> SendAsync(IHost host, ICommand command) => DomainEventsInTheCommandTests.SendAsync(host, command);

    private static Task<List<WalletId>> OpenWalletsAsync(IHost host, int count) => DomainEventsInTheCommandTests.OpenWalletsAsync(host, count);

    private static Task<long> TotalAsync(string db, IEnumerable<WalletId> wallets) => DomainEventsInTheCommandTests.TotalAsync(db, wallets);

    private static Task<long> BalanceAsync(string db, WalletId wallet) => DomainEventsInTheCommandTests.BalanceAsync(db, wallet);

    private static Task<long> DeadLettersAsync(string db) => DomainEventsInTheCommandTests.DeadLettersAsync(db);

    private static Task SettleAsync(IReadOnlyCollection<TransferId> transfers, TimeSpan timeout) =>
        DomainEventsInTheCommandTests.SettleAsync(transfers, timeout);

    // §6.3, §6.4, §6.5: 2000 parallel transfers on 40 wallets with a frozen recipient. The chain CoinsSent →
    // CoinsReceived → CoinsTransferred runs in every transfer.
    [Fact]
    public async Task Two_thousand_parallel_transfers_keep_the_sum_and_announce_each_committed_transfer_once()
    {
        var (host, db) = await DomainEventsInTheCommandTests.StartFreshAsync(postgres);
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, WalletCount);
        var frozen = wallets[^1];
        (await SendAsync(host, new FreezeWallet(frozen))).IsSuccess.Should().BeTrue();

        var random = new Random(40);
        var transfers = Enumerable.Range(0, 2000).Select(_ =>
        {
            var from = wallets[random.Next(WalletCount - 1)]; // the frozen wallet cannot send
            var to = wallets[random.Next(WalletCount)];
            return new SendCoins(TransferId.New(), from, to == from ? frozen : to, random.Next(1, 20));
        }).ToList();

        using var gate = new SemaphoreSlim(50);
        var results = await Task.WhenAll(transfers.Select(async transfer =>
        {
            await gate.WaitAsync();
            try
            {
                return (transfer, result: await SendAsync(host, transfer));
            }
            finally
            {
                gate.Release();
            }
        }));

        var committed = results.Where(r => r.result.IsSuccess).Select(r => r.transfer.Transfer).ToList();
        var refused = results.Where(r => r.result.IsFailure).GroupBy(r => r.result.FirstError.Code)
            .ToDictionary(g => g.Key, g => g.Count());
        var repeated = committed.Count(t => Probe.Attempts.GetValueOrDefault(t) > 1);
        output.WriteLine($"committed {committed.Count}; refused {string.Join(", ", refused.Select(r => $"{r.Key} x{r.Value}"))}; " +
                         $"committed after a repeat {repeated}");

        committed.Count.Should().BeGreaterThan(1500, "most transfers go through: conflicts are repeated");
        results.Where(r => r.transfer.To == frozen).Should().OnlyContain(r => r.result.IsFailure, "a frozen wallet receives nothing");
        (await TotalAsync(db, wallets)).Should().Be(WalletCount * StartingBalance, "no coins are created or lost");
        (await BalanceAsync(db, frozen)).Should().Be(StartingBalance);
        repeated.Should().BeGreaterThan(0, "the load makes transfers lose races and run again");

        await SettleAsync(committed, TimeSpan.FromMinutes(2));
        committed.Should().OnlyContain(t => CoinsTransferredSubscriber.Delivered.GetValueOrDefault(t.Value) == 1,
            "a committed transfer, repeated or not, is announced once");
        results.Where(r => r.result.IsFailure).Should()
            .OnlyContain(r => !CoinsTransferredSubscriber.Delivered.ContainsKey(r.transfer.Transfer.Value), "a refused one never");
        (await DeadLettersAsync(db)).Should().Be(0);
        await host.StopAsync();
    }
}
