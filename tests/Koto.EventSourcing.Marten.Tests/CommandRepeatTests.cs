using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Wolverine;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record PurseId(Guid Value) : StronglyTypedId<Guid>(Value);

[NoHandler]
public sealed record PurseOpened(Guid PurseId) : DomainEvent;

[NoHandler]
public sealed record PurseMoved(Guid PurseId, int Delta) : DomainEvent;

public sealed record PurseEmpty() : Error("wallet.purse.insufficient-funds", "Not enough coins.");

public sealed class Purse : EventSourcedAggregateRoot<PurseId>
{
    private Purse() { }

    public int Balance { get; private set; }

    public static Purse Open(int coins)
    {
        var purse = new Purse();
        purse.RaiseEvent(new PurseOpened(Guid.NewGuid()));
        purse.RaiseEvent(new PurseMoved(purse.Id.Value, coins));
        return purse;
    }

    public Result Withdraw(int coins)
    {
        if (Balance < coins)
            return new PurseEmpty();
        RaiseEvent(new PurseMoved(Id.Value, -coins));
        return Result.Ok;
    }

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case PurseOpened opened:
                Id = new PurseId(opened.PurseId);
                break;
            case PurseMoved moved:
                Balance += moved.Delta;
                break;
        }
    }
}

public sealed record PurseWithdrawn : IntegrationEvent
{
    public const string Topic = "wallet.purse-withdrawn";

    public string Tag { get; init; } = "";
}

public static class PurseWithdrawnHandler
{
    private static readonly ConcurrentQueue<string> Seen = new();

    public static int Count(string tag) => Seen.Count(t => t == tag);

    public static void Handle(PurseWithdrawn withdrawn) => Seen.Enqueue(withdrawn.Tag);
}

public static class PurseRival
{
    public static IServiceProvider Services = null!;
    public static readonly ConcurrentDictionary<string, int> Runs = new();

    public static int RunsOf(string tag) => Runs.GetValueOrDefault(tag);
}

public sealed record WithdrawFromPurse(
    PurseId Id, int Coins, string Tag, bool RivalEmptiesItFirst = false, bool RawSql = false, bool FailAfter = false,
    bool OnlySql = false) : ICommand;

public sealed class WithdrawFromPurseHandler(
    IEventSourcedRepository<Purse, PurseId> purses, IIntegrationEventPublisher publisher, IDocumentSession session)
    : ICommandHandler<WithdrawFromPurse>
{
    public async Task<AppResult> HandleAsync(WithdrawFromPurse command, CancellationToken ct = default)
    {
        var run = PurseRival.Runs.AddOrUpdate(command.Tag, 1, (_, n) => n + 1);
        var purse = (await purses.GetByIdAsync(command.Id, ct))!;
        var withdrawn = purse.Withdraw(command.Coins);
        if (withdrawn.IsFailure)
            return withdrawn.Errors;
        if (!command.OnlySql)
        {
            purses.Append(purse);
            await publisher.PublishAsync(new PurseWithdrawn { Tag = command.Tag, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        }

        if (command.RawSql)
        {
            await using var audit = new NpgsqlCommand("INSERT INTO purse_audit(tag) VALUES ($1)", session.Connection);
            audit.Parameters.AddWithValue(command.Tag);
            await audit.ExecuteNonQueryAsync(ct);
        }

        if (command.RivalEmptiesItFirst && run == 1)
        {
            // Another request takes the money while this one runs: in a flow of its own, as a request has.
            Task rivalRequest;
            using (ExecutionContext.SuppressFlow())
            {
                rivalRequest = Task.Run(async () =>
                {
                    await using var scope = PurseRival.Services.CreateAsyncScope();
                    var rivalPurses = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Purse, PurseId>>();
                    var rival = (await rivalPurses.GetByIdAsync(command.Id, ct))!;
                    _ = rival.Withdraw(rival.Balance);
                    rivalPurses.Append(rival);
                    await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
                }, ct);
            }

            await rivalRequest;
        }

        if (command.FailAfter)
            return new PurseEmpty();
        return Result.Ok;
    }
}

/// <summary>
/// A Marten command is repeated in its own scope after a full rollback (ADR-035, review 2026-12 round 2: N1, N4):
/// the outbox of a losing attempt never sends anything, the handler's SQL is part of the command.
/// </summary>
public sealed class CommandRepeatTests : IAsyncLifetime
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        _host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Development) // a test host owns its schema, as WebApplicationFactory does
            .UseWolverine(opts => opts.Discovery.IncludeAssembly(typeof(PurseWithdrawnHandler).Assembly))
            .ConfigureServices(services =>
            {
                services.AddKotoMarten(_postgres.GetConnectionString());
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true); // a test host: no consumers
                services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
                services.AddTransient<ICommandHandler<WithdrawFromPurse>, WithdrawFromPurseHandler>();
            })
            .StartAsync();
        PurseRival.Services = _host.Services;

        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand("CREATE TABLE purse_audit(tag text)", connection);
        await create.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _postgres.DisposeAsync();
    }

    private async Task<PurseId> Open(int coins)
    {
        var purse = Purse.Open(coins);
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Purse, PurseId>>().Append(purse);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return purse.Id;
    }

    private async Task<long> Audited(string tag)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM purse_audit WHERE tag = $1", connection);
        count.Parameters.AddWithValue(tag);
        return Convert.ToInt64(await count.ExecuteScalarAsync());
    }

    private static async Task Delivered(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !condition())
            await Task.Delay(100);
        condition().Should().BeTrue(what);
    }

    // N1 (Marten): the repeat answered "insufficient funds"; the next commit of the scope must not carry the
    // losing attempt's envelope.
    [Fact]
    public async Task A_command_that_lost_the_race_and_then_failed_announces_nothing_even_when_the_scope_commits_again()
    {
        var purse = await Open(10);
        var other = await Open(10);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            var first = await dispatcher.SendAsync(new WithdrawFromPurse(purse, 7, "m-never", RivalEmptiesItFirst: true));
            var second = await dispatcher.SendAsync(new WithdrawFromPurse(other, 1, "m-next"));

            first.FirstError.Code.Should().Be("wallet.purse.insufficient-funds");
            second.IsSuccess.Should().BeTrue();
        }

        PurseRival.RunsOf("m-never").Should().Be(2);
        await Delivered(() => PurseWithdrawnHandler.Count("m-next") == 1, "the second command's event");
        await Task.Delay(Settle);
        PurseWithdrawnHandler.Count("m-never").Should().Be(0);
    }

    [Fact]
    public async Task A_command_repeated_after_a_lost_race_announces_once()
    {
        var purse = await Open(10);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            // The rival empties the purse, so the repeat withdraws nothing — and succeeds.
            (await dispatcher.SendAsync(new WithdrawFromPurse(purse, 0, "m-once", RivalEmptiesItFirst: true))).IsSuccess.Should().BeTrue();
            (await dispatcher.SendAsync(new WithdrawFromPurse(purse, 0, "m-after"))).IsSuccess.Should().BeTrue();
        }

        PurseRival.RunsOf("m-once").Should().Be(2);
        await Delivered(() => PurseWithdrawnHandler.Count("m-after") == 1, "the second command's event");
        await Task.Delay(Settle);
        PurseWithdrawnHandler.Count("m-once").Should().Be(1);
    }

    // N4 (Marten): SQL the handler runs on the session's connection is part of the command.
    [Fact]
    public async Task Raw_sql_of_a_failed_command_is_rolled_back_with_it()
    {
        var purse = await Open(10);
        await using var scope = _host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new WithdrawFromPurse(purse, 1, "m-raw-fail", RawSql: true, FailAfter: true));

        result.IsFailure.Should().BeTrue();
        (await Audited("m-raw-fail")).Should().Be(0);
    }

    [Fact]
    public async Task Raw_sql_of_a_failed_command_is_not_committed_by_the_next_command_of_the_scope()
    {
        var purse = await Open(10);
        await using var scope = _host.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        (await dispatcher.SendAsync(new WithdrawFromPurse(purse, 1, "m-raw-failed-first", RawSql: true, FailAfter: true))).IsFailure.Should().BeTrue();
        (await dispatcher.SendAsync(new WithdrawFromPurse(purse, 1, "m-raw-then-ok"))).IsSuccess.Should().BeTrue();

        (await Audited("m-raw-failed-first")).Should().Be(0);
        await using var read = _host.Services.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Purse, PurseId>>().GetByIdAsync(purse))!
            .Balance.Should().Be(9);
    }

    [Fact]
    public async Task Raw_sql_of_a_repeated_command_runs_once()
    {
        var purse = await Open(10);
        await using var scope = _host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new WithdrawFromPurse(purse, 0, "m-raw-repeat", RivalEmptiesItFirst: true, RawSql: true));

        result.IsSuccess.Should().BeTrue();
        PurseRival.RunsOf("m-raw-repeat").Should().Be(2);
        (await Audited("m-raw-repeat")).Should().Be(1);
    }

    [Fact]
    public async Task A_command_that_stores_nothing_but_its_own_sql_commits_that_sql()
    {
        var purse = await Open(10);
        await using var scope = _host.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        (await dispatcher.SendAsync(new WithdrawFromPurse(purse, 1, "m-only-sql", RawSql: true, OnlySql: true))).IsSuccess.Should().BeTrue();
        (await dispatcher.SendAsync(new WithdrawFromPurse(purse, 1, "m-then-store", RawSql: true))).IsSuccess.Should().BeTrue();

        (await Audited("m-only-sql")).Should().Be(1);
        (await Audited("m-then-store")).Should().Be(1);
        await using var read = _host.Services.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Purse, PurseId>>().GetByIdAsync(purse))!
            .Balance.Should().Be(9);
        await Delivered(() => PurseWithdrawnHandler.Count("m-then-store") == 1, "the stored command's event");
    }
}
