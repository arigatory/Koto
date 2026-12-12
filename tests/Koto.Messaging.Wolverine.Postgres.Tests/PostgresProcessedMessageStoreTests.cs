using AwesomeAssertions;
using Koto.Messaging.Wolverine.Consuming;
using Npgsql;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.Options;
using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests;

/// <summary>A database of its own for the classes of <see cref="PostgresCollection"/>, in the container of the assembly.</summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync() => ConnectionString = await TestPostgres.CreateDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;
}

[CollectionDefinition(nameof(PostgresCollection))]
public sealed class PostgresCollection : ICollectionFixture<PostgresContainerFixture>;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Integration")] // Docker
public sealed class PostgresProcessedMessageStoreTests
{
    private readonly PostgresContainerFixture _fixture;

    public PostgresProcessedMessageStoreTests(PostgresContainerFixture fixture) => _fixture = fixture;

    private static PostgresProcessedMessageStore CreateStore(
        Npgsql.NpgsqlDataSource dataSource,
        TimeSpan? window = null,
        Action<PostgresProcessedMessageStoreOptions>? configure = null,
        TimeSpan? claimTimeout = null,
        bool createSchema = true)
    {
        var storeOptions = new PostgresProcessedMessageStoreOptions();
        configure?.Invoke(storeOptions);

        var wolverineOptions = new KotoWolverineOptions();
        if (window is not null)
            wolverineOptions.IdempotencyWindow = window.Value;
        if (claimTimeout is not null)
            wolverineOptions.IdempotencyClaimTimeout = claimTimeout.Value;

        var store = new PostgresProcessedMessageStore(
            dataSource,
            Options.Create(storeOptions),
            Options.Create(wolverineOptions));
        // What the host does when it is starting (ADR-030 §8); the store itself never creates the table.
        if (createSchema)
            store.CreateSchemaAsync().GetAwaiter().GetResult();
        return store;
    }

    // The copy being handled: IntegrationEventConsumerBase passes the Wolverine envelope id.
    private static readonly Guid Holder = Guid.NewGuid();

    private Npgsql.NpgsqlDataSource DataSource() => Npgsql.NpgsqlDataSource.Create(_fixture.ConnectionString);

    [Fact]
    public async Task Claim_complete_and_a_later_copy_survive_a_new_store_instance()
    {
        await using var dataSource = DataSource();
        var messageId = Guid.NewGuid();

        var writer = CreateStore(dataSource);
        (await writer.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
        await writer.CompleteAsync("mail", messageId, Holder);

        // A new store instance stands for a restart: the in-memory store would have forgotten.
        var reader = CreateStore(dataSource);
        (await reader.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // runtime B4: one table for the service, key = EventId only — the second consumer was skipped as a duplicate.
    [Fact]
    public async Task Two_consumers_of_one_event_claim_it_independently()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
        await store.CompleteAsync("mail", messageId, Holder);

        (await store.TryClaimAsync("wallet", messageId, Holder)).Should().Be(MessageClaim.Claimed);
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
            .Select(i => (i % 2 == 0 ? a : b).TryClaimAsync("mail", messageId, Guid.NewGuid())));

        claims.Count(c => c == MessageClaim.Claimed).Should().Be(1);
        claims.Where(c => c != MessageClaim.Claimed).Should().OnlyContain(c => c == MessageClaim.InProgress);
    }

    [Fact]
    public async Task A_released_claim_can_be_taken_by_the_retry()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId, Holder);
        await store.ReleaseAsync("mail", messageId, Holder);

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task A_completed_entry_is_not_released()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId, Holder);
        await store.CompleteAsync("mail", messageId, Holder);
        await store.ReleaseAsync("mail", messageId, Holder);

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // probe4-consumer 3: a second copy with the same envelope id took a live claim over and did the work again.
    [Fact]
    public async Task A_live_claim_is_not_taken_over_by_its_own_holder_until_it_misses_renewals()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, claimTimeout: TimeSpan.FromSeconds(2));
        var messageId = Guid.NewGuid();

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.InProgress);
        await Task.Delay(1200);

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed, "no renewal for half the timeout");
    }

    [Fact]
    public async Task An_abandoned_claim_expires_after_the_claim_timeout()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, claimTimeout: TimeSpan.FromMilliseconds(100));
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId, Holder);
        await Task.Delay(300);

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task A_processed_entry_expires_after_the_window()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, window: TimeSpan.FromMilliseconds(50));
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId, Holder);
        await store.CompleteAsync("mail", messageId, Holder);
        await Task.Delay(200);

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task DeleteExpired_removes_only_entries_outside_window()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, window: TimeSpan.FromSeconds(2),
            configure: o => o.Table = "cleanup_test");
        var expired = Guid.NewGuid();
        await store.TryClaimAsync("mail", expired, Holder);
        await store.CompleteAsync("mail", expired, Holder);
        await Task.Delay(2500);

        var fresh = Guid.NewGuid();
        await store.TryClaimAsync("mail", fresh, Holder);
        await store.CompleteAsync("mail", fresh, Holder);

        var deleted = await store.DeleteExpiredAsync();

        deleted.Should().Be(1);
        (await store.TryClaimAsync("mail", fresh, Holder)).Should().Be(MessageClaim.AlreadyProcessed);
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

        await store.TryClaimAsync("mail", messageId, Holder);
        await store.CompleteAsync("mail", messageId, Holder);

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // rereview-runtime N10: the new version dropped the preview.9 table while old replicas still used it (42703).
    [Fact]
    public async Task The_table_of_the_previous_version_is_left_for_its_replicas()
    {
        await using var dataSource = DataSource();
        await using (var create = dataSource.CreateCommand("""
            CREATE SCHEMA IF NOT EXISTS legacy;
            CREATE TABLE legacy.processed_messages (message_id uuid PRIMARY KEY, processed_at timestamptz NOT NULL DEFAULT now());
            INSERT INTO legacy.processed_messages (message_id) VALUES (gen_random_uuid());
            """))
        {
            await create.ExecuteNonQueryAsync();
        }

        var store = CreateStore(dataSource, configure: o => o.Schema = "legacy");
        var messageId = Guid.NewGuid();

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
        await store.CompleteAsync("mail", messageId, Holder);
        (await store.TryClaimAsync("mail", messageId, Guid.NewGuid())).Should().Be(MessageClaim.AlreadyProcessed);

        // What an old replica does keeps working: its table, its columns, its rows.
        await using var old = dataSource.CreateCommand(
            "INSERT INTO legacy.processed_messages (message_id, processed_at) VALUES (gen_random_uuid(), now()); " +
            "SELECT count(*) FROM legacy.processed_messages WHERE processed_at IS NOT NULL");
        (await old.ExecuteScalarAsync()).Should().Be(2L);
    }

    [Fact]
    public async Task A_configured_table_with_the_previous_shape_stops_the_store_instead_of_being_dropped()
    {
        await using var dataSource = DataSource();
        await using (var create = dataSource.CreateCommand("""
            CREATE SCHEMA IF NOT EXISTS legacy_named;
            CREATE TABLE legacy_named.processed_messages (message_id uuid PRIMARY KEY, processed_at timestamptz NOT NULL DEFAULT now());
            """))
        {
            await create.ExecuteNonQueryAsync();
        }

        var store = CreateStore(dataSource, configure: o => { o.Schema = "legacy_named"; o.Table = "processed_messages"; }, createSchema: false);

        var act = () => store.CreateSchemaAsync();

        (await act.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Contain("preview.9");
    }

    // ── Holder, renewal, completion in the consumer's transaction (ADR-037) ──

    [Fact]
    public async Task The_next_attempt_of_the_same_copy_claims_again_after_its_release_and_another_copy_waits()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
        (await store.TryClaimAsync("mail", messageId, Guid.NewGuid())).Should().Be(MessageClaim.InProgress);

        await store.ReleaseAsync("mail", messageId, Holder);   // what a failed attempt does
        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
    }

    // rereview-runtime N15: a consumer slower than the claim timeout lost its claim to a parallel copy.
    [Fact]
    public async Task A_renewed_claim_outlives_the_claim_timeout()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, claimTimeout: TimeSpan.FromMilliseconds(600));
        var messageId = Guid.NewGuid();

        await store.TryClaimAsync("mail", messageId, Holder);
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(300);
            await store.RenewAsync("mail", messageId, Holder);
        }

        (await store.TryClaimAsync("mail", messageId, Guid.NewGuid())).Should().Be(MessageClaim.InProgress);
    }

    [Fact]
    public async Task A_completion_in_a_committed_transaction_marks_the_message_processed()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();
        await store.TryClaimAsync("mail", messageId, Holder);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            (await store.TryCompleteInTransactionAsync("mail", messageId, Holder, transaction)).Should().BeTrue();
            await transaction.CommitAsync();
        }

        (await store.TryClaimAsync("mail", messageId, Guid.NewGuid())).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // rereview-runtime N2: the work rolled back, the mark stayed, and Wolverine's retry was skipped as a duplicate.
    [Fact]
    public async Task A_completion_in_a_rolled_back_transaction_leaves_the_message_to_the_retry()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();
        await store.TryClaimAsync("mail", messageId, Holder);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            (await store.TryCompleteInTransactionAsync("mail", messageId, Holder, transaction)).Should().BeTrue();
            await transaction.RollbackAsync();
        }
        await store.ReleaseAsync("mail", messageId, Holder);   // the failed attempt releases its claim

        (await store.TryClaimAsync("mail", messageId, Holder)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task A_completion_whose_claim_was_taken_over_refuses_the_transaction()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource, claimTimeout: TimeSpan.FromMilliseconds(100));
        var messageId = Guid.NewGuid();
        await store.TryClaimAsync("mail", messageId, Holder);
        await Task.Delay(300);
        (await store.TryClaimAsync("mail", messageId, Guid.NewGuid())).Should().Be(MessageClaim.Claimed);

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var act = () => store.TryCompleteInTransactionAsync("mail", messageId, Holder, transaction);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*took the claim over*");
    }

    // A commit Marten retries runs the participants again in a new transaction; a second mark of the same copy holds.
    [Fact]
    public async Task A_completion_in_a_transaction_can_be_repeated()
    {
        await using var dataSource = DataSource();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();
        await store.TryClaimAsync("mail", messageId, Holder);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            (await store.TryCompleteInTransactionAsync("mail", messageId, Holder, transaction)).Should().BeTrue();
            (await store.TryCompleteInTransactionAsync("mail", messageId, Holder, transaction)).Should().BeTrue();
            await transaction.CommitAsync();
        }

        (await store.TryClaimAsync("mail", messageId, Guid.NewGuid())).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // review3-runtime 3: the store and the command must share the database; a command in another database finds no
    // claim there and refuses to commit instead of marking nothing.
    [Fact]
    public async Task A_transaction_on_another_database_refuses_to_commit()
    {
        await using var dataSource = DataSource();
        await using (var create = dataSource.CreateCommand("CREATE DATABASE other_db"))
            await create.ExecuteNonQueryAsync();
        var store = CreateStore(dataSource);
        var messageId = Guid.NewGuid();
        await store.TryClaimAsync("mail", messageId, Holder);
        var other = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = "other_db" };
        await using var otherSource = NpgsqlDataSource.Create(other.ConnectionString);
        CreateStore(otherSource); // the table exists there too

        await using var connection = await otherSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var act = () => store.TryCompleteInTransactionAsync("mail", messageId, Holder, transaction);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another database*");
    }

    [Fact]
    public async Task Two_replicas_creating_the_schema_at_once_both_succeed()
    {
        await using var replicaA = DataSource();
        await using var replicaB = DataSource();
        var a = CreateStore(replicaA, configure: o => o.Schema = "race", createSchema: false);
        var b = CreateStore(replicaB, configure: o => o.Schema = "race", createSchema: false);

        var act = () => Task.WhenAll(a.CreateSchemaAsync(), b.CreateSchemaAsync());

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
            using var dataSource = Npgsql.NpgsqlDataSource.Create(_fixture.ConnectionString);
            _ = CreateStore(dataSource, configure: o => o.Table = bad);
        };

        act.Should().Throw<ArgumentException>();
    }
}
