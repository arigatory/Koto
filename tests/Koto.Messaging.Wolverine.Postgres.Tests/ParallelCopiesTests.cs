using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Postgres.Tests;

public sealed record PointsTransferred(Guid TransferId) : IntegrationEvent;

// runtime I8, probe-b I6 (runs/8: received 55, processed_messages 54): two copies of one event on two replicas.
[Collection(nameof(PostgresCollection))]
public sealed class ParallelCopiesTests(PostgresContainerFixture fixture)
{
    private sealed class LedgerConsumer(IProcessedMessageStore store, Counter counter)
        : IntegrationEventConsumerBase<PointsTransferred>(store, NullLogger<IntegrationEventConsumerBase<PointsTransferred>>.Instance)
    {
        protected override async Task ConsumeAsync(PointsTransferred @event, CancellationToken ct)
        {
            await Task.Delay(200, ct);
            Interlocked.Increment(ref counter.Value);
        }
    }

    private sealed class Counter
    {
        public int Value;
    }

    private static PostgresProcessedMessageStore Replica(NpgsqlDataSource dataSource) => new(
        dataSource,
        Options.Create(new PostgresProcessedMessageStoreOptions { Schema = "replicas" }),
        Options.Create(new KotoWolverineOptions()));

    [Fact]
    public async Task Two_replicas_receiving_one_event_at_once_consume_it_once_and_the_loser_is_retried()
    {
        await using var replicaA = NpgsqlDataSource.Create(fixture.Container.GetConnectionString());
        await using var replicaB = NpgsqlDataSource.Create(fixture.Container.GetConnectionString());
        var consumed = new Counter();
        var a = new LedgerConsumer(Replica(replicaA), consumed);
        var b = new LedgerConsumer(Replica(replicaB), consumed);
        var @event = new PointsTransferred(Guid.NewGuid()) { OccurredAt = DateTimeOffset.UnixEpoch };

        var outcomes = await Task.WhenAll(
            Run(a.HandleAsync(@event, new Envelope(@event), CancellationToken.None)),
            Run(b.HandleAsync(@event, new Envelope(@event), CancellationToken.None)));

        consumed.Value.Should().Be(1);
        // The loser either meets the winner at work (MessageInProgressException, so Wolverine retries it) or, when it
        // arrives after the winner finished, skips the event as done. Under load both happen; neither consumes twice.
        outcomes.Should().OnlyContain(e => e == null || e is MessageInProgressException);
        outcomes.Count(e => e is MessageInProgressException).Should().BeLessThanOrEqualTo(1);

        // Wolverine's retry of the losing copy finds the event done and skips it.
        await a.HandleAsync(@event, new Envelope(@event), CancellationToken.None);
        consumed.Value.Should().Be(1);
    }

    private static async Task<Exception?> Run(Task task)
    {
        try { await task; return null; }
        catch (Exception ex) { return ex; }
    }
}
