using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koto.Application.Tests;

/// <summary>
/// A write conflict is a value: the transaction owner rolls the attempt back, repeats the command in the same scope
/// and, when the attempts run out, answers with a 409-class error instead of throwing (ADR-029, ADR-035).
/// </summary>
public sealed class TransactionConflictTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────────

    /// <summary>What happened across all scopes: which scope ran which step.</summary>
    private sealed class Journal
    {
        private int _scopes;
        public List<string> Calls { get; } = [];
        public int NextScopeNumber() => Interlocked.Increment(ref _scopes);
        public void Add(string call) { lock (Calls) Calls.Add(call); }
    }

    /// <summary>One per scope: lets a test see that every attempt got its own scope.</summary>
    private sealed class ScopeNumber(Journal journal)
    {
        public int Value { get; } = journal.NextScopeNumber();
    }

    private sealed class ScopedUow(Journal journal, ScopeNumber scope) : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default) { journal.Add($"begin#{scope.Value}"); return Task.CompletedTask; }
        public Task CommitAsync(CancellationToken ct = default) { journal.Add($"commit#{scope.Value}"); return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct = default) { journal.Add($"rollback#{scope.Value}"); return Task.CompletedTask; }
    }

    /// <summary>Fails with <see cref="Failures"/> exceptions in turn, then succeeds.</summary>
    private sealed class Script
    {
        public Queue<Exception> Failures { get; } = new();
    }

    private sealed record Withdraw(int Amount) : ICommand<int>;

    private sealed class WithdrawHandler(Script script, Journal journal, ScopeNumber scope) : ICommandHandler<Withdraw, int>
    {
        public Task<AppResult<int>> HandleAsync(Withdraw command, CancellationToken ct = default)
        {
            journal.Add($"handle#{scope.Value}");
            lock (script)
            {
                if (script.Failures.TryDequeue(out var failure))
                    throw failure;
            }

            return Task.FromResult(AppResult<int>.Success(command.Amount));
        }
    }

    private sealed record Close : ICommand;

    private sealed class CloseHandler(Script script) : ICommandHandler<Close>
    {
        public Task<AppResult> HandleAsync(Close command, CancellationToken ct = default)
        {
            lock (script)
            {
                if (script.Failures.TryDequeue(out var failure))
                    throw failure;
            }

            return Task.FromResult(AppResult.Ok);
        }
    }

    /// <summary>The stand-in for a provider exception that carries a SQLSTATE (Npgsql's PostgresException does).</summary>
    private sealed class FakeDbException(string sqlState, string message = "database said no") : DbException(message)
    {
        public override string SqlState { get; } = sqlState;
    }

    private static (ServiceProvider Provider, Journal Journal, Script Script) Build(
        int? maxAttempts = null, bool logging = false, Action<IServiceCollection>? configure = null)
    {
        var journal = new Journal();
        var script = new Script();
        var services = new ServiceCollection();
        services.AddSingleton(journal);
        services.AddSingleton(script);
        services.AddScoped<ScopeNumber>();
        services.AddScoped<IUnitOfWork, ScopedUow>();
        services.AddKotoApplication(
            o =>
            {
                if (logging)
                    o.AddLoggingBehavior();
                if (maxAttempts is { } attempts)
                    o.AddTransactionBehavior(attempts);
                else
                    o.AddTransactionBehavior();
                o.ValidateHandlers = false;
            });
        services.AddTransient<ICommandHandler<Withdraw, int>, WithdrawHandler>();
        services.AddTransient<ICommandHandler<Close>, CloseHandler>();
        configure?.Invoke(services);
        return (services.BuildServiceProvider(validateScopes: true), journal, script);
    }

    private static async Task<AppResult<int>> SendInNewScope(ServiceProvider provider, ICommand<int> command)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_conflict_repeats_the_command_in_the_same_scope_after_the_rollback()
    {
        var (provider, journal, script) = Build();
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(7);
        journal.Calls.Should().Equal("begin#1", "handle#1", "rollback#1", "begin#1", "handle#1", "commit#1");
    }

    [Fact]
    public async Task A_conflict_wrapped_by_the_storage_is_recognised_anywhere_in_the_exception_chain()
    {
        var (provider, journal, script) = Build();
        script.Failures.Enqueue(new InvalidOperationException("save failed", new DBConcurrencyException("row changed")));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
        journal.Calls.Should().Contain("commit#1");
    }

    [Theory]
    [InlineData("40001")] // serialization_failure
    [InlineData("40P01")] // deadlock_detected
    [InlineData("55P03")] // lock_not_available: lock_timeout or NOWAIT
    public async Task A_serialization_failure_a_deadlock_or_a_lock_timeout_is_a_conflict_too(string sqlState)
    {
        var (provider, _, script) = Build();
        script.Failures.Enqueue(new FakeDbException(sqlState));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task When_the_attempts_run_out_the_conflict_is_an_error_value_not_an_exception()
    {
        var (provider, journal, script) = Build(maxAttempts: 2);
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));
        script.Failures.Enqueue(new DBConcurrencyException("row changed again"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("general.aggregate.conflict");
        result.FirstError.Should().BeOfType<EnrichedError>().Which.Inner.Should().BeOfType<AggregateConflict>()
            .Which.Attempts.Should().Be(2);
        journal.Calls.Should().Equal("begin#1", "handle#1", "rollback#1", "begin#1", "handle#1", "rollback#1");
    }

    [Fact]
    public async Task A_command_without_a_value_gets_the_conflict_error_too()
    {
        var (provider, _, script) = Build(maxAttempts: 1);
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Close());

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("general.aggregate.conflict");
    }

    [Fact]
    public async Task A_unique_violation_is_repeated_and_then_answered_with_already_exists()
    {
        var (provider, journal, script) = Build(maxAttempts: 2);
        script.Failures.Enqueue(new FakeDbException("23505"));
        script.Failures.Enqueue(new FakeDbException("23505"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("general.aggregate.already-exists");
        journal.Calls.Count(c => c.StartsWith("handle", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task A_unique_violation_that_disappears_on_the_next_attempt_is_a_success()
    {
        var (provider, _, script) = Build();
        script.Failures.Enqueue(new FakeDbException("23505"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Any_other_exception_is_rethrown_as_it_is_after_the_rollback()
    {
        var (provider, journal, script) = Build();
        var cause = new FakeDbException("P0001");
        script.Failures.Enqueue(cause);

        var act = () => SendInNewScope(provider, new Withdraw(7));

        (await act.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(cause);
        journal.Calls.Should().Equal("begin#1", "handle#1", "rollback#1");
    }

    /// <summary>Scoped state an auth middleware fills by mutation before the command runs (review N6).</summary>
    private sealed class CurrentUser
    {
        public string? Name { get; set; }
    }

    private sealed record Rename : ICommand;

    private sealed class RenameHandler(Script script, Journal journal, CurrentUser user) : ICommandHandler<Rename>
    {
        public Task<AppResult> HandleAsync(Rename command, CancellationToken ct = default)
        {
            journal.Add($"user:{user.Name ?? "<none>"}");
            lock (script)
            {
                if (script.Failures.TryDequeue(out var failure))
                    throw failure;
            }

            return Task.FromResult(AppResult.Ok);
        }
    }

    [Fact]
    public async Task The_repeat_sees_the_state_the_request_put_into_its_scope()
    {
        var (provider, journal, script) = Build(configure: s =>
        {
            s.AddScoped<CurrentUser>();
            s.AddTransient<ICommandHandler<Rename>, RenameHandler>();
        });
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().Name = "alice";
        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Rename());

        result.IsSuccess.Should().BeTrue();
        journal.Calls.Where(c => c.StartsWith("user:", StringComparison.Ordinal)).Should().Equal("user:alice", "user:alice");
    }

    /// <summary>Collects every log line written through <c>ILogger&lt;T&gt;</c>.</summary>
    private sealed class LogSink
    {
        public List<(LogLevel Level, string Category, string Message, Exception? Exception)> Entries { get; } = [];
    }

    private sealed class SinkLogger<T>(LogSink sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (sink.Entries)
                sink.Entries.Add((logLevel, typeof(T).Name, formatter(state, exception), exception));
        }
    }

    [Fact]
    public async Task A_lost_race_that_is_repeated_is_logged_at_debug_without_a_stack_trace_not_as_an_error()
    {
        var sink = new LogSink();
        var (provider, _, script) = Build(logging: true, configure: s =>
        {
            s.AddSingleton(sink);
            s.AddSingleton(typeof(ILogger<>), typeof(SinkLogger<>));
        });
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
        sink.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
        sink.Entries.Should().NotContain(e => e.Exception != null);
        sink.Entries.Should().ContainSingle(e => e.Message.Contains("lost a write conflict", StringComparison.Ordinal))
            .Which.Level.Should().Be(LogLevel.Debug);
        // One request, logged once by LoggingBehavior: the repeat stays inside the transaction behavior.
        sink.Entries.Count(e => e.Message.StartsWith("Handling Withdraw", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task By_default_a_command_runs_five_times_before_it_gives_up()
    {
        var (provider, journal, script) = Build();
        for (var i = 0; i < 5; i++)
            script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.FirstError.Should().BeOfType<EnrichedError>().Which.Inner.Should().BeOfType<AggregateConflict>()
            .Which.Attempts.Should().Be(5);
        journal.Calls.Count(c => c.StartsWith("handle", StringComparison.Ordinal)).Should().Be(5);
    }

    [Fact]
    public async Task A_command_that_gave_up_says_so_and_points_to_LockAsync()
    {
        var sink = new LogSink();
        var (provider, _, script) = Build(maxAttempts: 2, configure: s =>
        {
            s.AddSingleton(sink);
            s.AddSingleton(typeof(ILogger<>), typeof(SinkLogger<>));
        });
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));
        script.Failures.Enqueue(new FakeDbException("40P01"));

        _ = await SendInNewScope(provider, new Withdraw(7));

        var gaveUp = sink.Entries.Should().ContainSingle(e => e.Message.Contains("gave up", StringComparison.Ordinal)).Subject;
        gaveUp.Level.Should().Be(LogLevel.Warning);
        gaveUp.Exception.Should().BeNull();
        gaveUp.Message.Should().Contain("Withdraw lost the race 2 times (deadlock) and gave up")
            .And.Contain("LockAsync");
    }

    [Fact]
    public async Task A_command_that_gave_up_after_a_lock_timeout_points_to_whoever_holds_the_rows_not_to_LockAsync()
    {
        var sink = new LogSink();
        var (provider, _, script) = Build(maxAttempts: 1, configure: s =>
        {
            s.AddSingleton(sink);
            s.AddSingleton(typeof(ILogger<>), typeof(SinkLogger<>));
        });
        script.Failures.Enqueue(new FakeDbException("55P03"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.FirstError.Code.Should().Be("general.aggregate.conflict");
        var gaveUp = sink.Entries.Should().ContainSingle(e => e.Message.Contains("gave up", StringComparison.Ordinal)).Subject;
        gaveUp.Message.Should().Contain("(lock timeout)").And.Contain("held them too long").And.NotContain("LockAsync(");
    }

    [Fact]
    public async Task A_duplicate_that_gave_up_does_not_suggest_a_lock()
    {
        var sink = new LogSink();
        var (provider, _, script) = Build(maxAttempts: 1, configure: s =>
        {
            s.AddSingleton(sink);
            s.AddSingleton(typeof(ILogger<>), typeof(SinkLogger<>));
        });
        script.Failures.Enqueue(new FakeDbException("23505"));

        _ = await SendInNewScope(provider, new Withdraw(7));

        sink.Entries.Should().ContainSingle(e => e.Message.Contains("gave up", StringComparison.Ordinal))
            .Which.Message.Should().NotContain("LockAsync");
    }

    // The 409 does not say which key: with a second unique index (an email, a number) the warning names the
    // constraint, as the database did. The values of the row are in the DETAIL and stay out of the log.
    [Fact]
    public async Task A_duplicate_that_gave_up_names_the_key_the_database_named_without_the_values_of_the_row()
    {
        var sink = new LogSink();
        var (provider, _, script) = Build(maxAttempts: 1, configure: s =>
        {
            s.AddSingleton(sink);
            s.AddSingleton(typeof(ILogger<>), typeof(SinkLogger<>));
        });
        script.Failures.Enqueue(new InvalidOperationException(
            "An error occurred while saving the entity changes.",
            new FakeDbException(
                "23505",
                "23505: duplicate key value violates unique constraint \"IX_Users_Email\"" + Environment.NewLine + Environment.NewLine +
                "DETAIL: Key (\"Email\")=(ann@example.com) already exists.")));

        _ = await SendInNewScope(provider, new Withdraw(7));

        sink.Entries.Should().ContainSingle(e => e.Message.Contains("gave up", StringComparison.Ordinal))
            .Which.Message.Should()
            .Contain("(the same key written by another command: 23505: duplicate key value violates unique constraint \"IX_Users_Email\")")
            .And.Contain("general.aggregate.already-exists")
            .And.NotContain("DETAIL").And.NotContain("ann@example.com");
    }

    [Fact]
    public void The_number_of_attempts_must_be_at_least_one()
    {
        var act = () => new KotoApplicationOptions().AddTransactionBehavior(maxAttempts: 0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
