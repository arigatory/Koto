using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using Wolverine;

namespace Koto.Messaging.Wolverine.Postgres.Tests;

// runtime I8, probe-b I6 (runs/8: received 55, processed_messages 54): two copies of one event on two replicas.
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Integration")] // Docker
public sealed class ParallelCopiesTests(PostgresContainerFixture fixture)
{
    // A test double, consumed directly: not a message of any host.
    private sealed record PointsTransferred(Guid TransferId) : IntegrationEvent;

    private sealed record Record(Guid TransferId) : ICommand;

    /// <summary>The command pipeline of a replica: slow enough for the copies to meet.</summary>
    private sealed class Ledger(Counter counter) : ICqrsDispatcher
    {
        public async Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default)
        {
            await Task.Delay(200, ct);
            Interlocked.Increment(ref counter.Value);
            return AppResult.Ok;
        }

        public Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class LedgerConsumer(IProcessedMessageStore store, Counter counter)
        : IntegrationEventConsumerBase<PointsTransferred>(
            new Ledger(counter), store, NullLogger<IntegrationEventConsumerBase<PointsTransferred>>.Instance)
    {
        protected override ValueTask<ICommandBase> ToCommandAsync(PointsTransferred @event, CancellationToken ct) => new(new Record(@event.TransferId));
    }

    private sealed class Counter
    {
        public int Value;
    }

    private static PostgresProcessedMessageStore Replica(NpgsqlDataSource dataSource)
    {
        var store = new PostgresProcessedMessageStore(
            dataSource,
            Options.Create(new PostgresProcessedMessageStoreOptions { Schema = "replicas" }),
            Options.Create(new KotoWolverineOptions()));
        store.CreateSchemaAsync().GetAwaiter().GetResult(); // what the host does when it is starting
        return store;
    }

    [Fact]
    public async Task Two_replicas_receiving_one_event_at_once_consume_it_once_and_the_loser_is_retried()
    {
        await using var replicaA = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var replicaB = NpgsqlDataSource.Create(fixture.ConnectionString);
        var consumed = new Counter();
        var a = new LedgerConsumer(Replica(replicaA), consumed);
        var b = new LedgerConsumer(Replica(replicaB), consumed);
        var @event = new PointsTransferred(Guid.NewGuid()) { OccurredAt = DateTimeOffset.UnixEpoch };

        var outcomes = await Task.WhenAll(
            Run(a.HandleAsync(@event, Copy(@event), CancellationToken.None)),
            Run(b.HandleAsync(@event, Copy(@event), CancellationToken.None)));

        consumed.Value.Should().Be(1);
        // The loser meets the winner at work, waits for its outcome and skips the event as done (reprobe-b N7: no
        // exception for Wolverine to log as a failure).
        outcomes.Should().OnlyContain(e => e == null);

        // A later copy finds the event done and skips it.
        await a.HandleAsync(@event, Copy(@event), CancellationToken.None);
        consumed.Value.Should().Be(1);
    }

    private static IMessageContext Copy(PointsTransferred @event)
    {
        var context = Substitute.For<IMessageContext>();
        context.Envelope.Returns(new global::Wolverine.Envelope(@event));
        return context;
    }

    private static async Task<Exception?> Run(Task task)
    {
        try { await task; return null; }
        catch (Exception ex) { return ex; }
    }
}
