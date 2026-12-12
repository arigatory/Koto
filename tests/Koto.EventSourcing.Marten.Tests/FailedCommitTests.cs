using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Koto.Tests.Shared;

namespace Koto.EventSourcing.Marten.Tests;

// --- A tab opened by a command; the handler of its event refuses, throws or opens another tab, as the tab says ---

public sealed record TabId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record TabOpened(Guid TabId, string Mode, string Tag) : DomainEvent;

public sealed record TabRefused(string Tag) : Error("tabs.tab.refused", "The tab is refused.");

public sealed class Tab : EventSourcedAggregateRoot<TabId>
{
    private Tab() { }

    public string Tag { get; private set; } = "";

    public static Tab Open(string mode, string tag)
    {
        var tab = new Tab();
        tab.RaiseEvent(new TabOpened(Guid.NewGuid(), mode, tag));
        return tab;
    }

    protected override void Apply(IDomainEvent @event)
    {
        if (@event is TabOpened opened)
        {
            Id = new TabId(opened.TabId);
            Tag = opened.Tag;
        }
    }
}

/// <summary>"refuse" refuses, "throw" throws, "cycle" opens one more tab of the same mode (forever), "ok" agrees.</summary>
public sealed class OnTabOpened(IEventSourcedRepository<Tab, TabId> tabs) : IDomainEventHandler<TabOpened>
{
    public Task<AppResult> HandleAsync(TabOpened opened, CancellationToken ct)
    {
        switch (opened.Mode)
        {
            case "refuse":
                return Task.FromResult<AppResult>(new TabRefused(opened.Tag));
            case "throw":
                throw new InvalidOperationException("The handler of the tab broke.");
            case "cycle":
                tabs.Append(Tab.Open("cycle", opened.Tag + "+"));
                break;
        }

        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>Writes a row with its own SQL on the session's connection, then opens a tab.</summary>
public sealed record OpenTab(string Mode, string Tag) : ICommand;

public sealed class OpenTabHandler(IEventSourcedRepository<Tab, TabId> tabs, IDocumentSession session) : ICommandHandler<OpenTab>
{
    public async Task<AppResult> HandleAsync(OpenTab command, CancellationToken ct = default)
    {
        await using var audit = new NpgsqlCommand("INSERT INTO tab_audit(tag) VALUES ($1)", (NpgsqlConnection)session.Connection!);
        audit.Parameters.AddWithValue(command.Tag);
        await audit.ExecuteNonQueryAsync(ct);
        tabs.Append(Tab.Open(command.Mode, command.Tag));
        return AppResult.Ok;
    }
}

/// <summary>
/// review4-runtime blocker 1: a commit that fails before Marten saves — a domain event handler refuses, throws, or the
/// handlers never stop — rolls the session's transaction back itself. The SQL the failed command ran on
/// <c>session.Connection</c> is never committed by the next command of the scope, and the connection does not wait
/// "idle in transaction" for the scope to end.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class FailedCommitTests : IAsyncLifetime
{
    private string _connectionString = "";

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestPostgres.CreateDatabaseAsync();
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand("CREATE TABLE tab_audit(tag text)", connection);
            await create.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKotoMartenWithoutOutbox(_connectionString);
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<OpenTab>, OpenTabHandler>();
        services.AddTransient<IDomainEventHandler<TabOpened>, OnTabOpened>();
        _provider = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
    }

    private async Task<long> ScalarAsync(string sql, string? tag = null)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        if (tag is not null)
            command.Parameters.AddWithValue(tag);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task<long> AuditRowsAsync(string tag) => ScalarAsync("SELECT count(*) FROM tab_audit WHERE tag = $1", tag);

    private Task<long> IdleInTransactionAsync() =>
        // The container is shared by the assembly: only the connections of this test's database count.
        ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'");

    private static async Task<object> SendAsync(ICqrsDispatcher dispatcher, ICommand command)
    {
        try
        {
            var result = await dispatcher.SendAsync(command);
            return result.IsSuccess ? "ok" : result.FirstError.Code;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    [Theory]
    [InlineData("refuse")]
    [InlineData("throw")]
    [InlineData("cycle")]
    public async Task A_failed_command_leaves_nothing_for_the_next_command_of_the_scope(string mode)
    {
        var failed = $"{mode}-{Guid.NewGuid():N}";
        var next = $"next-{Guid.NewGuid():N}";
        await using var scope = _provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        var first = await SendAsync(dispatcher, new OpenTab(mode, failed));
        var second = await SendAsync(dispatcher, new OpenTab("ok", next));

        first.Should().NotBe("ok");
        second.Should().Be("ok");
        (await AuditRowsAsync(failed)).Should().Be(0, "the SQL of the failed command was rolled back with it");
        (await AuditRowsAsync(next)).Should().Be(1);
        (await ScalarAsync("SELECT count(*) FROM mt_streams")).Should().Be(1, "only the second command's tab is stored");
    }

    [Theory]
    [InlineData("refuse")]
    [InlineData("throw")]
    [InlineData("cycle")]
    public async Task A_failed_command_does_not_hold_its_connection_in_a_transaction(string mode)
    {
        await using var scope = _provider.CreateAsyncScope();

        await SendAsync(scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>(), new OpenTab(mode, $"{mode}-{Guid.NewGuid():N}"));

        (await IdleInTransactionAsync()).Should().Be(0, "the scope is still alive, but its transaction is over");
    }

    [Fact]
    public async Task A_refusal_answers_the_command_with_the_handlers_error()
    {
        await using var scope = _provider.CreateAsyncScope();

        var answer = await SendAsync(scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>(), new OpenTab("refuse", "r"));

        answer.Should().Be("tabs.tab.refused");
    }

    // Without TransactionBehavior: the caller opens the transaction and commits; nobody calls RollbackAsync after a
    // failed commit. The commit rolls back by itself and forgets the attempt, so a later commit of the scope writes only
    // what was staged after it.
    [Fact]
    public async Task A_failed_direct_commit_rolls_back_and_forgets_the_attempt()
    {
        var failed = $"direct-{Guid.NewGuid():N}";
        await using var scope = _provider.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var tabs = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Tab, TabId>>();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        await unitOfWork.BeginTransactionAsync();
        await using (var audit = new NpgsqlCommand("INSERT INTO tab_audit(tag) VALUES ($1)", (NpgsqlConnection)session.Connection!))
        {
            audit.Parameters.AddWithValue(failed);
            await audit.ExecuteNonQueryAsync();
        }

        var refused = Tab.Open("refuse", failed);
        tabs.Append(refused);
        var commit = () => unitOfWork.CommitAsync();
        await commit.Should().ThrowAsync<DomainEventRefusedException>();

        (await IdleInTransactionAsync()).Should().Be(0);
        var later = Tab.Open("ok", "later");
        tabs.Append(later);
        await unitOfWork.CommitAsync();

        (await AuditRowsAsync(failed)).Should().Be(0);
        (await tabs.GetByIdAsync(refused.Id)).Should().BeNull("the refused tab is not written by the later commit");
        await using var read = _provider.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Tab, TabId>>().GetByIdAsync(later.Id))
            .Should().NotBeNull();
    }
}
