using Microsoft.Extensions.DependencyInjection.Extensions;
using Koto.Messaging.Wolverine.Consuming;
using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wallets;
using Wolverine;

namespace Koto.Messaging.Wolverine.Postgres.Tests.EventRoad;

/// <summary>
/// ADR-036, the owner's decision 2 of the 2026-12 re-review: a rule over two aggregates through a domain event has one
/// road. A transfer debits the sender and raises CoinsSent (with a value object inside); <see cref="CreditTheRecipient"/>
/// credits the recipient through the dispatcher and returns the coins when the recipient refuses. Under 2000 parallel
/// transfers, a frozen recipient, a crash before the commit and redelivered events the sum of the balances holds and
/// no transfer is credited twice (reprobe-b N1–N4).
/// </summary>
public sealed class RuleOverTwoAggregatesTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private const int WalletCount = 40;
    private const int StartingBalance = 1000;

    private static async Task<IHost> StartAsync(string connectionString, Action<IServiceCollection>? extra = null) =>
        await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(connectionString);
                opts.UseKotoInProcessMessaging(typeof(CreditTheRecipient).Assembly);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<WalletDb>(o => o.UseNpgsql(connectionString));
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(connectionString);
                services.AddKotoApplication(o => o.AddTransactionBehavior(maxAttempts: 20), typeof(SendCoins).Assembly);
                extra?.Invoke(services);
            })
            .StartAsync();

    private async Task<(IHost Host, string ConnectionString)> StartFreshAsync(Action<IServiceCollection>? extra = null)
    {
        var connectionString = await postgres.CreateDatabaseAsync("road_" + Guid.NewGuid().ToString("N")[..8]);
        var host = await StartAsync(connectionString, extra);
        await using var scope = host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WalletDb>().Database;
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
        return (host, connectionString);
    }

    private static async Task<AppResult> SendAsync(IHost host, ICommand command)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    private static async Task<List<WalletId>> OpenWalletsAsync(IHost host, int count)
    {
        var wallets = Enumerable.Range(0, count).Select(_ => WalletId.New()).ToList();
        foreach (var wallet in wallets)
            (await SendAsync(host, new OpenWallet(wallet, StartingBalance))).IsSuccess.Should().BeTrue();
        return wallets;
    }

    private static async Task<long> TotalAsync(string connectionString, IEnumerable<WalletId> wallets)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT coalesce(sum("Balance"), 0) FROM "Wallets" WHERE "Id" = ANY($1)""", connection);
        command.Parameters.AddWithValue(wallets.Select(w => w.Value).ToArray());
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> BalanceAsync(string connectionString, WalletId wallet) =>
        await TotalAsync(connectionString, [wallet]);

    private static async Task<long> HandledAsync(string connectionString, IEnumerable<TransferId> transfers)
    {
        var eventIds = transfers.Select(t => Probe.Raised[t].EventId).ToArray();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM koto.consumed_messages
            WHERE consumer = $1 AND completed_at IS NOT NULL AND message_id = ANY($2)
            """, connection);
        command.Parameters.AddWithValue(typeof(CreditTheRecipient).FullName!);
        command.Parameters.AddWithValue(eventIds);
        try
        {
            return (long)(await command.ExecuteScalarAsync())!;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return 0; // the store creates its table on the first claim
        }
    }

    /// <summary>Waits until the handler has completed every transfer's event.</summary>
    private static async Task SettleAsync(string connectionString, IReadOnlyCollection<TransferId> transfers, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        long handled = 0;
        while (DateTime.UtcNow < deadline)
        {
            handled = await HandledAsync(connectionString, transfers);
            if (handled == transfers.Count)
                return;
            await Task.Delay(250);
        }

        handled.Should().Be(transfers.Count, "every CoinsSent must be handled by CreditTheRecipient in time");
    }

    [Fact]
    public async Task Two_thousand_parallel_transfers_keep_the_sum_with_a_frozen_recipient_and_a_crash_before_the_commit()
    {
        var (host, connectionString) = await StartFreshAsync();
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, WalletCount);
        var frozen = wallets[^1];
        (await SendAsync(host, new FreezeWallet(frozen))).IsSuccess.Should().BeTrue();

        var random = new Random(36);
        var transfers = Enumerable.Range(0, 2000).Select(i =>
        {
            var from = wallets[random.Next(WalletCount - 1)]; // the frozen wallet cannot send
            var to = wallets[random.Next(WalletCount)];
            return new SendCoins(TransferId.New(), from, to == from ? frozen : to, random.Next(1, 20));
        }).ToList();
        foreach (var crash in transfers.Where((_, i) => i % 97 == 0))
            Probe.CrashOnce[crash.Transfer] = true;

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
        committed.Count.Should().BeGreaterThan(1500, "most transfers go through: conflicts are repeated, few wallets run dry");
        await SettleAsync(connectionString, committed, TimeSpan.FromMinutes(3));

        (await TotalAsync(connectionString, wallets)).Should().Be(WalletCount * StartingBalance,
            "no coins are created or lost: every committed send is received once or returned once");
        (await BalanceAsync(connectionString, frozen)).Should().Be(StartingBalance, "a frozen wallet receives nothing");
        var toFrozen = results.Where(r => r.result.IsSuccess && r.transfer.To == frozen).Select(r => r.transfer.Transfer).ToList();
        toFrozen.Should().NotBeEmpty();
        toFrozen.Should().OnlyContain(t => Probe.Returned.ContainsKey(t), "every refused transfer is compensated");
        var crashed = transfers.Where((_, i) => i % 97 == 0).Select(t => t.Transfer)
            .Intersect(committed).Except(toFrozen).ToList();
        crashed.Should().NotBeEmpty();
        Probe.CrashOnce.Keys.Intersect(crashed).Should().BeEmpty("every receive that died before its commit ran again");

        await host.StopAsync();
    }

    [Fact]
    public async Task Events_delivered_again_after_a_restart_are_not_credited_twice()
    {
        var (host, connectionString) = await StartFreshAsync();
        var wallets = await OpenWalletsAsync(host, 4);
        var transfers = new List<TransferId>();
        for (var i = 0; i < 20; i++)
        {
            var transfer = new SendCoins(TransferId.New(), wallets[i % 2], wallets[2 + (i % 2)], 5);
            (await SendAsync(host, transfer)).IsSuccess.Should().BeTrue();
            transfers.Add(transfer.Transfer);
        }

        await SettleAsync(connectionString, transfers, TimeSpan.FromMinutes(1));
        var before = await TotalAsync(connectionString, wallets[2..]);
        await host.StopAsync();
        host.Dispose();

        // What a node that died before acknowledging leaves behind: the same events (same EventId) delivered again by a
        // new process, twice and in parallel.
        using var restarted = await StartAsync(connectionString);
        var bus = restarted.Services.GetRequiredService<IMessageBus>();
        var replays = transfers.Select(t => Probe.Raised[t]).SelectMany(e => new[] { e, e }).ToList();
        await Task.WhenAll(replays.Select(e => bus.PublishAsync(e).AsTask()));
        await Task.Delay(TimeSpan.FromSeconds(5));

        (await TotalAsync(connectionString, wallets[2..])).Should().Be(before);
        (await TotalAsync(connectionString, wallets)).Should().Be(4 * StartingBalance);
        await restarted.StopAsync();
    }

    // ADR-036 after ADR-035/037: the mark "handled" is written in the transaction of the reaction's command, so a process
    // that dies between the commit and a separate completion cannot make the event run again. The store is asked to
    // complete in the transaction and never on its own; a refused reaction rolls its mark back with it.
    [Fact]
    public async Task The_mark_commits_in_the_transaction_of_the_reaction()
    {
        var spy = new SpyStore();
        var (host, connectionString) = await StartFreshAsync(services => services.Replace(
            ServiceDescriptor.Singleton<IProcessedMessageStore>(sp =>
                spy.Wrap(sp.GetRequiredService<PostgresProcessedMessageStore>()))));
        using var _ = host;
        var wallets = await OpenWalletsAsync(host, 3);
        (await SendAsync(host, new FreezeWallet(wallets[2]))).IsSuccess.Should().BeTrue();
        var transfers = new List<TransferId>();
        foreach (var to in new[] { wallets[1], wallets[2] })
        {
            var transfer = new SendCoins(TransferId.New(), wallets[0], to, 5);
            (await SendAsync(host, transfer)).IsSuccess.Should().BeTrue();
            transfers.Add(transfer.Transfer);
        }

        await SettleAsync(connectionString, transfers, TimeSpan.FromMinutes(1));

        spy.InTransaction.Should().Be(2, "the credit and the compensation each wrote the mark in their own transaction");
        spy.Separately.Should().Be(0);
        (await TotalAsync(connectionString, wallets)).Should().Be(3 * StartingBalance);
        Probe.Returned.Should().ContainKey(transfers[1]);
        await host.StopAsync();
    }

    private sealed class SpyStore
    {
        private int _inTransaction;
        private int _separately;

        public int InTransaction => _inTransaction;

        public int Separately => _separately;

        public IProcessedMessageStore Wrap(IProcessedMessageStore inner) => new Spy(inner, this);

        private sealed class Spy(IProcessedMessageStore inner, SpyStore counts) : IProcessedMessageStore
        {
            public TimeSpan ClaimTimeout => inner.ClaimTimeout;

            public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
                inner.TryClaimAsync(consumer, messageId, holder, ct);

            public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
                inner.RenewAsync(consumer, messageId, holder, ct);

            public System.Data.Common.DbTransaction? TransactionOf(IMessageContext context) => inner.TransactionOf(context);

            public async Task<bool> TryCompleteInTransactionAsync(
                string consumer, Guid messageId, Guid holder, System.Data.Common.DbTransaction transaction, CancellationToken ct = default)
            {
                var written = await inner.TryCompleteInTransactionAsync(consumer, messageId, holder, transaction, ct);
                if (written)
                    Interlocked.Increment(ref counts._inTransaction);
                return written;
            }

            public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
            {
                Interlocked.Increment(ref counts._separately);
                return inner.CompleteAsync(consumer, messageId, holder, ct);
            }

            public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
                inner.ReleaseAsync(consumer, messageId, holder, ct);
        }
    }
}
