using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

public sealed record TallyId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record TallyBumped(TallyId Id, string Tag) : DomainEvent;

public sealed record TallyFull() : Error("tallies.tally.full", "The tally is full.");

public sealed class Tally : AggregateRoot<TallyId>
{
    private Tally() { }

    public int Value { get; private set; }

    public int Max { get; private set; }

    public static Tally Create(int max) => new() { Id = new TallyId(Guid.NewGuid()), Max = max };

    public Result Bump(string tag)
    {
        if (Value >= Max)
            return new TallyFull();
        Value++;
        AddDomainEvent(new TallyBumped(Id, tag));
        return Result.Ok;
    }
}

public sealed class TallyDb(DbContextOptions<TallyDb> options) : KotoDbContext(options)
{
    public DbSet<Tally> Tallies => Set<Tally>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Tally>(b =>
        {
            b.ToTable("tallies");
            b.HasKey(t => t.Id);
        });
}

public sealed record TallyAnnounced : IntegrationEvent
{
    public const string Topic = "tallies.announced";

    public string Tag { get; init; } = "";
}

public sealed record TallyBumpedOutside : IntegrationEvent
{
    public const string Topic = "tallies.bumped";

    public string Tag { get; init; } = "";
}

/// <summary>What left the service, by tag, and how often the domain event handler ran.</summary>
public static class TallyOutside
{
    public static readonly ConcurrentQueue<string> Bumped = new();
    public static readonly ConcurrentQueue<string> Announced = new();
    public static readonly ConcurrentDictionary<string, int> HandlerRuns = new();

    public static int BumpedCount(string tag) => Bumped.Count(t => t == tag);

    public static int AnnouncedCount(string tag) => Announced.Count(t => t == tag);
}

/// <summary>The domain event handler of the tally (ADR-040): it runs in the commit and tells other services.</summary>
public sealed class TellAboutTheBump(IIntegrationEventPublisher publisher) : IDomainEventHandler<TallyBumped>
{
    public async Task<AppResult> HandleAsync(TallyBumped bumped, CancellationToken ct)
    {
        TallyOutside.HandlerRuns.AddOrUpdate(bumped.Tag, 1, (_, n) => n + 1);
        await publisher.PublishAsync(new TallyBumpedOutside { Tag = bumped.Tag, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        return AppResult.Ok;
    }
}

public static class TallyBumpedOutsideHandler
{
    public static void Handle(TallyBumpedOutside bumped) => TallyOutside.Bumped.Enqueue(bumped.Tag);
}

public static class TallyAnnouncedHandler
{
    public static void Handle(TallyAnnounced announced) => TallyOutside.Announced.Enqueue(announced.Tag);
}

/// <summary>Scoped state an auth middleware fills by mutation (the current user, the tenant).</summary>
public sealed class TallyUser
{
    public string? Name { get; set; }
}

/// <summary>Lets a test change the row behind the handler's back, so the first attempt loses the race.</summary>
public static class Rival
{
    public static string ConnectionString = "";
    public static readonly ConcurrentDictionary<string, int> Runs = new();
    public static readonly ConcurrentQueue<string> UsersSeen = new();

    public static int RunsOf(string tag) => Runs.GetValueOrDefault(tag);

    /// <summary>On the first run only: touches the row (a lost race) or fills the tally (the repeat answers "full").</summary>
    public static async Task InterfereOnFirstRunAsync(string tag, TallyId id, bool fill)
    {
        if (Runs.AddOrUpdate(tag, 1, (_, n) => n + 1) != 1)
            return;
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        var sql = fill
            ? """UPDATE tallies SET "Value" = "Max" WHERE "Id" = $1"""
            : """UPDATE tallies SET "Max" = "Max" WHERE "Id" = $1""";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(id.Value);
        await command.ExecuteNonQueryAsync();
    }
}

public sealed record BumpTally(
    TallyId Id, string Tag, bool LoseTheRace = false, bool FillMeanwhile = false, bool Announce = false,
    bool RawSql = false, bool FailAfter = false) : ICommand;

public sealed class BumpTallyHandler(
    IRepository<Tally, TallyId> tallies, TallyDb db, TallyUser user, IIntegrationEventPublisher publisher)
    : ICommandHandler<BumpTally>
{
    public async Task<AppResult> HandleAsync(BumpTally command, CancellationToken ct = default)
    {
        Rival.UsersSeen.Enqueue($"{command.Tag}:{user.Name ?? "<none>"}");
        var tally = (await tallies.GetByIdAsync(command.Id, ct))!;
        var bumped = tally.Bump(command.Tag);
        if (bumped.IsFailure)
            return bumped.Errors;
        if (command.RawSql)
            await db.Database.ExecuteSqlRawAsync("INSERT INTO tally_audit(tag) VALUES ({0})", [command.Tag], ct);
        if (command.Announce)
            await publisher.PublishAsync(new TallyAnnounced { Tag = command.Tag, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        if (command.LoseTheRace || command.FillMeanwhile)
            await Rival.InterfereOnFirstRunAsync(command.Tag, command.Id, command.FillMeanwhile);
        if (command.FailAfter)
            return new TallyFull();
        return Result.Ok;
    }
}

/// <summary>
/// The command is repeated in its own scope after a full rollback (ADR-035, review 2026-12 round 2: N1, N4, N5, N6):
/// nothing of a losing attempt survives — not its rows, not its raw SQL, not the events waiting for the commit. The
/// domain event handler runs again with the repeat, and one set of integration events leaves (ADR-040).
/// </summary>
public sealed class CommandRepeatTests : IAsyncLifetime
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var connection = _postgres.GetConnectionString();
        Rival.ConnectionString = connection;

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.IncludeAssembly(typeof(TallyBumpedOutsideHandler).Assembly);
                opts.PersistMessagesWithPostgresql(connection);
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.UseEntityFrameworkCoreTransactions();
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<TallyDb>(o => o.UseNpgsql(connection));
                services.AddScoped<TallyUser>();
                services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
                services.AddTransient<ICommandHandler<BumpTally>, BumpTallyHandler>();
                services.AddTransient<IDomainEventHandler<TallyBumped>, TellAboutTheBump>();
                services.AddScoped<IIntegrationEventPublisher, OutboxPublisher>();
            })
            .StartAsync();

        await using var scope = _host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TallyDb>().Database;
        var creator = (Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator)
            Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
                .GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>(database);
        await creator.CreateTablesAsync();
        await database.ExecuteSqlRawAsync("CREATE TABLE tally_audit(tag text)");
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _postgres.DisposeAsync();
    }

    /// <summary>The publisher of a service without Koto.Messaging.Wolverine: hands the event to the unit of work.</summary>
    private sealed class OutboxPublisher(IUnitOfWork unitOfWork) : IIntegrationEventPublisher
    {
        public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken ct = default)
        {
            ((IIntegrationEventOutbox)unitOfWork).Enqueue(integrationEvent);
            return Task.CompletedTask;
        }
    }

    private async Task<TallyId> NewTally(int max)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var tally = Tally.Create(max);
        scope.ServiceProvider.GetRequiredService<IRepository<Tally, TallyId>>().Add(tally);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return tally.Id;
    }

    private async Task<long> Scalar(string sql)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static Task Delivered(Func<bool> condition, string what) =>
        Eventually.AssertAsync(() => Task.FromResult(condition()), TimeSpan.FromSeconds(20), what);

    // N1: the repeat answered "full", so nothing of the command may leave — not even with the next commit of the scope.
    [Fact]
    public async Task A_command_that_lost_the_race_and_then_failed_announces_nothing_even_when_the_scope_commits_again()
    {
        var full = await NewTally(max: 1);
        var other = await NewTally(max: 10);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            var first = await dispatcher.SendAsync(new BumpTally(full, "n1-never", FillMeanwhile: true, Announce: true));
            var second = await dispatcher.SendAsync(new BumpTally(other, "n1-next"));

            first.FirstError.Code.Should().Be("tallies.tally.full");
            second.IsSuccess.Should().BeTrue();
        }

        await Delivered(() => TallyOutside.BumpedCount("n1-next") == 1, "the second command's event");
        await Task.Delay(Settle);
        TallyOutside.BumpedCount("n1-never").Should().Be(0);
        TallyOutside.AnnouncedCount("n1-never").Should().Be(0);
    }

    // N1: the repeat succeeded; its events leave once, the losing attempt's never.
    [Fact]
    public async Task Events_of_a_lost_attempt_do_not_leak_into_the_next_commit_of_the_scope()
    {
        var id = await NewTally(max: 10);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            (await dispatcher.SendAsync(new BumpTally(id, "n1-lost", LoseTheRace: true, Announce: true))).IsSuccess.Should().BeTrue();
            (await dispatcher.SendAsync(new BumpTally(id, "n1-second"))).IsSuccess.Should().BeTrue();
        }

        Rival.RunsOf("n1-lost").Should().Be(2);
        // The losing attempt fails when the commit saves the tally, before its handlers run; the repeat runs them.
        TallyOutside.HandlerRuns["n1-lost"].Should().Be(1);
        await Delivered(() => TallyOutside.BumpedCount("n1-second") == 1, "the second command's event");
        await Task.Delay(Settle);
        TallyOutside.BumpedCount("n1-lost").Should().Be(1);
        TallyOutside.AnnouncedCount("n1-lost").Should().Be(1);
        (await Scalar($"SELECT \"Value\" FROM tallies WHERE \"Id\" = '{id.Value}'")).Should().Be(2);
    }

    // N4: the handler's raw SQL is part of the command.
    [Fact]
    public async Task Raw_sql_of_a_failed_command_is_rolled_back_with_it()
    {
        var id = await NewTally(max: 5);
        await using var scope = _host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new BumpTally(id, "n4-fail", RawSql: true, FailAfter: true));

        result.IsFailure.Should().BeTrue();
        (await Scalar("SELECT count(*) FROM tally_audit WHERE tag = 'n4-fail'")).Should().Be(0);
    }

    [Fact]
    public async Task Raw_sql_of_a_repeated_command_runs_once()
    {
        var id = await NewTally(max: 5);
        await using var scope = _host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new BumpTally(id, "n4-repeat", LoseTheRace: true, RawSql: true));

        result.IsSuccess.Should().BeTrue();
        Rival.RunsOf("n4-repeat").Should().Be(2);
        (await Scalar("SELECT count(*) FROM tally_audit WHERE tag = 'n4-repeat'")).Should().Be(1);
    }

    // N6: the repeat runs in the request's scope.
    [Fact]
    public async Task The_repeat_sees_the_scoped_state_of_the_request()
    {
        var id = await NewTally(max: 5);
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TallyUser>().Name = "alice";

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new BumpTally(id, "n6-user", LoseTheRace: true));

        result.IsSuccess.Should().BeTrue();
        Rival.UsersSeen.Where(u => u.StartsWith("n6-user:", StringComparison.Ordinal))
            .Should().Equal("n6-user:alice", "n6-user:alice");
    }

    [Fact]
    public async Task Parallel_commands_respect_the_invariant_and_announce_only_what_happened()
    {
        var id = await NewTally(max: 5);

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
        {
            await using var scope = _host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
                .SendAsync(new BumpTally(id, $"par-{id.Value:N}", Announce: true));
        }));

        var tag = $"par-{id.Value:N}";
        (await Scalar($"SELECT \"Value\" FROM tallies WHERE \"Id\" = '{id.Value}'")).Should().Be(5);
        var succeeded = results.Count(r => r.IsSuccess);
        await Delivered(() => TallyOutside.BumpedCount(tag) >= succeeded, "the events of the commands that succeeded");
        await Task.Delay(Settle);
        TallyOutside.BumpedCount(tag).Should().Be(succeeded);
        TallyOutside.AnnouncedCount(tag).Should().Be(succeeded);
    }

    // N5: an explicit transaction around SaveChanges does not handle domain events; the save refuses at once (ADR-040).
    [Fact]
    public async Task SaveChanges_inside_an_explicit_transaction_refuses_events_nobody_handled()
    {
        var tally = Tally.Create(max: 5);
        _ = tally.Bump("n5-explicit");

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TallyDb>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Tallies.Add(tally);

            var save = () => db.SaveChangesAsync();

            (await save.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("TallyBumped");
        }

        (await Scalar($"SELECT count(*) FROM tallies WHERE \"Id\" = '{tally.Id.Value}'")).Should().Be(0);
    }

    [Fact]
    public async Task SaveChanges_inside_an_explicit_transaction_without_events_commits()
    {
        var tally = Tally.Create(max: 5);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TallyDb>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Tallies.Add(tally);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        (await Scalar($"SELECT count(*) FROM tallies WHERE \"Id\" = '{tally.Id.Value}'")).Should().Be(1);
    }

    [Fact]
    public async Task A_unit_of_work_commits_twice_in_one_scope_and_both_commits_send_their_events()
    {
        var first = Tally.Create(max: 5);
        var second = Tally.Create(max: 5);
        _ = first.Bump("twice-1");
        _ = second.Bump("twice-2");

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var tallies = scope.ServiceProvider.GetRequiredService<IRepository<Tally, TallyId>>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            tallies.Add(first);
            await unitOfWork.CommitAsync();
            tallies.Add(second);
            await unitOfWork.CommitAsync();
        }

        await Delivered(() => TallyOutside.BumpedCount("twice-1") == 1 && TallyOutside.BumpedCount("twice-2") == 1,
            "the events of both commits");
    }
}
