using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record Memo(string Id);

/// <summary>Writes a row with its own SQL, stores a memo, saves the session itself and then refuses or agrees.</summary>
public sealed record SaveHalfway(string Tag, bool Refuse) : ICommand;

public sealed record MemoRefused(string Tag) : Error("memos.memo.refused", "The memo is refused.");

public sealed class SaveHalfwayHandler(IDocumentSession session) : ICommandHandler<SaveHalfway>
{
    public async Task<AppResult> HandleAsync(SaveHalfway command, CancellationToken ct = default)
    {
        await using (var audit = new NpgsqlCommand("INSERT INTO memo_audit(tag) VALUES ($1)", (NpgsqlConnection)session.Connection!))
        {
            audit.Parameters.AddWithValue(command.Tag);
            await audit.ExecuteNonQueryAsync(ct);
        }

        session.Store(new Memo(command.Tag));
        await session.SaveChangesAsync(ct);
        return command.Refuse ? new MemoRefused(command.Tag) : AppResult.Ok;
    }
}

/// <summary>Stores a memo and leaves the commit to the unit of work.</summary>
public sealed record StoreAMemo(string Tag) : ICommand;

public sealed class StoreAMemoHandler(IDocumentSession session) : ICommandHandler<StoreAMemo>
{
    public Task<AppResult> HandleAsync(StoreAMemo command, CancellationToken ct = default)
    {
        session.Store(new Memo(command.Tag));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>Stores a memo, commits the unit of work itself, then stores a second one (owner decision 5.6).</summary>
public sealed record StoreTwoMemos(string Tag) : ICommand;

public sealed class StoreTwoMemosHandler(IDocumentSession session, IUnitOfWork unitOfWork) : ICommandHandler<StoreTwoMemos>
{
    public async Task<AppResult> HandleAsync(StoreTwoMemos command, CancellationToken ct = default)
    {
        session.Store(new Memo(command.Tag + "-first"));
        await unitOfWork.CommitAsync(ct);
        session.Store(new Memo(command.Tag + "-second"));
        return AppResult.Ok;
    }
}

/// <summary>
/// Owner decision C9 (review4-runtime 6): on Marten <c>session.SaveChangesAsync()</c> is the commit of the command's
/// transaction, so a handler that calls it commits half the command. While a command runs the call throws, as it does
/// for staged aggregates; outside a command the session saves as usual.
/// </summary>
public sealed class SaveInsideTheCommandTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using (var connection = new NpgsqlConnection(_postgres.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand("CREATE TABLE memo_audit(tag text)", connection);
            await create.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKotoMartenWithoutOutbox(_postgres.GetConnectionString(), o => o.Schema.For<Memo>());
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<SaveHalfway>, SaveHalfwayHandler>();
        services.AddTransient<ICommandHandler<StoreAMemo>, StoreAMemoHandler>();
        services.AddTransient<ICommandHandler<StoreTwoMemos>, StoreTwoMemosHandler>();
        _provider = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    private async Task<long> AuditRowsAsync(string tag)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM memo_audit WHERE tag = $1", connection);
        command.Parameters.AddWithValue(tag);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<Memo?> MemoAsync(string tag)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<Memo>(tag);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saving_the_session_while_a_command_runs_throws_and_commits_nothing(bool refuse)
    {
        var tag = $"halfway-{Guid.NewGuid():N}";
        await using var scope = _provider.CreateAsyncScope();

        var send = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new SaveHalfway(tag, refuse));

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*IDocumentSession.SaveChangesAsync*while a command runs*")
            .WithMessage("*unit of work*");
        (await AuditRowsAsync(tag)).Should().Be(0, "the command's own SQL rolls back with it");
        (await MemoAsync(tag)).Should().BeNull();
    }

    // Owner decision 5.6: the unit of work commits when the handler returns, never from inside it.
    [Fact]
    public async Task A_commit_of_the_unit_of_work_from_the_handler_throws_and_commits_nothing()
    {
        var tag = $"two-{Guid.NewGuid():N}";
        await using var scope = _provider.CreateAsyncScope();

        var send = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new StoreTwoMemos(tag));

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*IUnitOfWork.CommitAsync was called by StoreTwoMemos*");
        (await MemoAsync(tag + "-first")).Should().BeNull();
        (await MemoAsync(tag + "-second")).Should().BeNull();
    }

    [Fact]
    public async Task After_a_refused_save_the_next_command_of_the_scope_commits_only_its_own_work()
    {
        var failed = $"halfway-{Guid.NewGuid():N}";
        var next = $"next-{Guid.NewGuid():N}";
        await using var scope = _provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        var halfway = () => dispatcher.SendAsync(new SaveHalfway(failed, Refuse: false));
        await halfway.Should().ThrowAsync<InvalidOperationException>();
        (await dispatcher.SendAsync(new StoreAMemo(next))).IsSuccess.Should().BeTrue();

        (await MemoAsync(next)).Should().NotBeNull();
        (await MemoAsync(failed)).Should().BeNull();
        (await AuditRowsAsync(failed)).Should().Be(0);
    }

    [Fact]
    public async Task Outside_a_command_the_session_saves_as_usual()
    {
        var before = $"before-{Guid.NewGuid():N}";
        var command = $"command-{Guid.NewGuid():N}";
        var after = $"after-{Guid.NewGuid():N}";
        await using (var scope = _provider.CreateAsyncScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new Memo(before));
            await session.SaveChangesAsync();

            (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new StoreAMemo(command)))
                .IsSuccess.Should().BeTrue();

            session.Store(new Memo(after));
            await session.SaveChangesAsync();
        }

        (await MemoAsync(before)).Should().NotBeNull();
        (await MemoAsync(command)).Should().NotBeNull();
        (await MemoAsync(after)).Should().NotBeNull("the command is over, the scope's session saves again");
    }
}
