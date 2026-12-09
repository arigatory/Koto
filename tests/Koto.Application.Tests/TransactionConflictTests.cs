using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests;

/// <summary>
/// A write conflict is a value: the transaction owner repeats the command in a fresh scope and, when the
/// attempts run out, answers with a 409-class error instead of throwing (ADR-029).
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
        public bool HasActiveTransaction { get; private set; }
        public Task BeginTransactionAsync(CancellationToken ct = default) { journal.Add($"begin#{scope.Value}"); HasActiveTransaction = true; return Task.CompletedTask; }
        public Task CommitAsync(CancellationToken ct = default) { journal.Add($"commit#{scope.Value}"); HasActiveTransaction = false; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct = default) { journal.Add($"rollback#{scope.Value}"); HasActiveTransaction = false; return Task.CompletedTask; }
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

    /// <summary>Outer command whose handler dispatches <see cref="Withdraw"/> inside its own transaction.</summary>
    private sealed record Transfer : ICommand<int>;

    private sealed class TransferHandler(ICqrsDispatcher dispatcher) : ICommandHandler<Transfer, int>
    {
        public async Task<AppResult<int>> HandleAsync(Transfer command, CancellationToken ct = default) =>
            await dispatcher.SendAsync(new Withdraw(5), ct);
    }

    /// <summary>The stand-in for a provider exception that carries a SQLSTATE (Npgsql's PostgresException does).</summary>
    private sealed class FakeDbException(string sqlState) : DbException("database said no")
    {
        public override string SqlState { get; } = sqlState;
    }

    private static (ServiceProvider Provider, Journal Journal, Script Script) Build(int? maxAttempts = null)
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
                if (maxAttempts is { } attempts)
                    o.AddTransactionBehavior(attempts);
                else
                    o.AddTransactionBehavior();
                o.ValidateHandlers = false;
            });
        services.AddTransient<ICommandHandler<Withdraw, int>, WithdrawHandler>();
        services.AddTransient<ICommandHandler<Close>, CloseHandler>();
        services.AddTransient<ICommandHandler<Transfer, int>, TransferHandler>();
        return (services.BuildServiceProvider(validateScopes: true), journal, script);
    }

    private static async Task<AppResult<int>> SendInNewScope(ServiceProvider provider, ICommand<int> command)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_conflict_repeats_the_command_in_a_new_scope()
    {
        var (provider, journal, script) = Build();
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(7);
        journal.Calls.Should().Equal("begin#1", "handle#1", "rollback#1", "begin#2", "handle#2", "commit#2");
    }

    [Fact]
    public async Task A_conflict_wrapped_by_the_storage_is_recognised_anywhere_in_the_exception_chain()
    {
        var (provider, journal, script) = Build();
        script.Failures.Enqueue(new InvalidOperationException("save failed", new DBConcurrencyException("row changed")));

        var result = await SendInNewScope(provider, new Withdraw(7));

        result.IsSuccess.Should().BeTrue();
        journal.Calls.Should().Contain("commit#2");
    }

    [Theory]
    [InlineData("40001")] // serialization_failure
    [InlineData("40P01")] // deadlock_detected
    public async Task A_serialization_failure_or_a_deadlock_is_a_conflict_too(string sqlState)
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
        journal.Calls.Should().Equal("begin#1", "handle#1", "rollback#1", "begin#2", "handle#2", "rollback#2");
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

    [Fact]
    public async Task A_nested_command_does_not_repeat_itself_the_owner_of_the_transaction_repeats_the_whole()
    {
        var (provider, journal, script) = Build();
        script.Failures.Enqueue(new DBConcurrencyException("row changed"));

        var result = await SendInNewScope(provider, new Transfer());

        result.IsSuccess.Should().BeTrue();
        // Scope 1: the outer transaction; the nested Withdraw joined it and the conflict went up to the owner.
        // Scope 2: the whole Transfer again.
        journal.Calls.Should().Equal("begin#1", "handle#1", "rollback#1", "begin#2", "handle#2", "commit#2");
    }

    [Fact]
    public void The_number_of_attempts_must_be_at_least_one()
    {
        var act = () => new KotoApplicationOptions().AddTransactionBehavior(maxAttempts: 0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
