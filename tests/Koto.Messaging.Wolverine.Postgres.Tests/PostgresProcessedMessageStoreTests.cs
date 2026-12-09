using AwesomeAssertions;
using Koto.Messaging.Wolverine.Consuming;
using Npgsql;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace Koto.Messaging.Wolverine.Postgres.Tests;

public sealed class PostgresContainerFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17-alpine")
        .WithImage("postgres:17-alpine")
        .Build();

    public Task InitializeAsync() => Container.StartAsync();

    public Task DisposeAsync() => Container.DisposeAsync().AsTask();
}

[CollectionDefinition(nameof(PostgresCollection))]
public sealed class PostgresCollection : ICollectionFixture<PostgresContainerFixture>;

[Collection(nameof(PostgresCollection))]
public sealed class PostgresProcessedMessageStoreTests
{
    private readonly PostgresContainerFixture _fixture;

    public PostgresProcessedMessageStoreTests(PostgresContainerFixture fixture) => _fixture = fixture;

    private static PostgresProcessedMessageStore CreateStore(
        Npgsql.NpgsqlDataSource dataSource,
        TimeSpan? window = null,
        Action<PostgresProcessedMessageStoreOptions>? configure = null,
        TimeSpan? claimTimeout = null)
    {
        var storeOptions = new PostgresProcessedMessageStoreOptions();
        configure?.Invoke(storeOptions);

        var wolverineOptions = new KotoWolverineOptions();
        if (window is not null)
            wolverineOptions.IdempotencyWindow = window.Value;
        if (claimTimeout is not null)
            wolverineOptions.IdempotencyClaimTimeout = claimTimeout.Value;

        return new PostgresProcessedMessageStore(
            dataSource,
            Options.Create(storeOptions),
            Options.Create(wolverineOptions));
    }

    private Npgsql.NpgsqlDataSource DataSource() => Npgsql.NpgsqlDataSource.Create(_fixture.Container.GetConnectionString());

    [Fact]
    public async Task Claim_complete_and_a_later_copy_survive_a_new_store_instance()
    {
        await using var dataSource = DataSource();
        var messageId = Guid.NewGuid();

        var writer = CreateStore(dataSource);
        (await writer.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.Claimed);
        await writer.CompleteAsync("mail", messageId);

        // A new store instance stands for a restart: the in-memory store would have forgotten.
        var reader = CreateStore(dataSource);
        (await reader.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // runtime B4: one table for the service, key = EventId only — the second consumer was skipped as a duplicate.
    [Fact]
    public async Task Two_consumers_of_one_event_claim_it_independently()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.Claimed);
        await store.CompleteAsync("mail", messageId);

        (await store.TryClaimAsync("wallet", messageId)).Should().Be(MessageClaim.Claimed);
    }

    // runtime I8, probe-b I6: two parallel copies were both processed (received 55, processed_messages 54).
    [Fact]
    public async Task Of_parallel_copies_on_two_replicas_exactly_one_claims_the_event()
    {
        await using var replicaA = DataSource();
        await using var replicaB = DataSource();
        var a = CreateStore(replicaA);
        var b = CreateStore(replicaB);
        var messageId = Guid.NewGuid();

        var claims = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => (i % 2 == 0 ? a : b).TryClaimAsync("mail", messageId)));

        claims.Count(c => c == MessageClaim.Claimed).Should().Be(1);
        claims.Where(c => c != MessageClaim.Claimed).Should().OnlyContain(c => c == MessageClaim.InProgress);
    }

    [Fact]
    public async Task A_released_claim_can_be_taken_by_the_retry()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId);
        await store.ReleaseAsync("mail", messageId);

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task A_completed_entry_is_not_released()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId);
        await store.CompleteAsync("mail", messageId);
        await store.ReleaseAsync("mail", messageId);

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    [Fact]
    public async Task An_abandoned_claim_expires_after_the_claim_timeout()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, claimTimeout: TimeSpan.FromMilliseconds(100));
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId);
        await Task.Delay(300);

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task A_processed_entry_expires_after_the_window()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, window: TimeSpan.FromMilliseconds(50));
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId);
        await store.CompleteAsync("mail", messageId);
        await Task.Delay(200);

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task DeleteExpired_removes_only_entries_outside_window()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, window: TimeSpan.FromSeconds(2),
            configure: o => o.Table = "cleanup_test");
        var expired = Guid.NewGuid();
        await store.TryClaimAsync("mail", expired);
        await store.CompleteAsync("mail", expired);
        await Task.Delay(2500);

        var fresh = Guid.NewGuid();
        await store.TryClaimAsync("mail", fresh);
        await store.CompleteAsync("mail", fresh);

        var deleted = await store.DeleteExpiredAsync();

        deleted.Should().Be(1);
        (await store.TryClaimAsync("mail", fresh)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    [Fact]
    public async Task Custom_schema_and_table_are_created_and_used()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, configure: o =>
        {
            o.Schema = "custom_schema";
            o.Table = "custom_dedup";
        });
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId);
        await store.CompleteAsync("mail", messageId);

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // The table of 0.5.0-preview.9 and earlier: (message_id PK, processed_at). Its rows carry no consumer, so they
    // cannot be kept; the table is replaced by the new one on first use.
    [Fact]
    public async Task The_table_of_the_previous_version_is_replaced_on_first_use()
    {
        await using var dataSource = DataSource();
        await using (var create = dataSource.CreateCommand("""
            CREATE SCHEMA IF NOT EXISTS legacy;
            CREATE TABLE legacy.processed_messages (message_id uuid PRIMARY KEY, processed_at timestamptz NOT NULL DEFAULT now());
            CREATE INDEX ix_processed_messages_processed_at ON legacy.processed_messages (processed_at);
            INSERT INTO legacy.processed_messages (message_id) VALUES (gen_random_uuid());
            """))
        {
            await create.ExecuteNonQueryAsync();
        }

        var store = CreateStore(dataSource, configure: o => o.Schema = "legacy");
        var messageId = Guid.NewGuid();

        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.Claimed);
        await store.CompleteAsync("mail", messageId);
        (await store.TryClaimAsync("mail", messageId)).Should().Be(MessageClaim.AlreadyProcessed);

        await using var columns = dataSource.CreateCommand(
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns " +
            "WHERE table_schema = 'legacy' AND table_name = 'processed_messages'");
        (await columns.ExecuteScalarAsync()).Should().Be("claimed_at,completed_at,consumer,message_id");
    }

    [Fact]
    public async Task Two_replicas_creating_the_schema_at_once_both_succeed()
    {
        await using var replicaA = DataSource();
        await using var replicaB = DataSource();
        var a = CreateStore(replicaA, configure: o => o.Schema = "race");
        var b = CreateStore(replicaB, configure: o => o.Schema = "race");

        var act = () => Task.WhenAll(a.TryClaimAsync("mail", Guid.NewGuid()), b.TryClaimAsync("mail", Guid.NewGuid()));

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("1bad")]
    [InlineData("bad-name")]
    [InlineData("Bad\"; DROP TABLE users; --")]
    [InlineData("")]
    public void Invalid_identifiers_are_rejected_at_construction(string bad)
    {
        var act = () =>
        {
            using var dataSource = Npgsql.NpgsqlDataSource.Create(_fixture.Container.GetConnectionString());
            _ = CreateStore(dataSource, configure: o => o.Table = bad);
        };

        act.Should().Throw<ArgumentException>();
    }
}
