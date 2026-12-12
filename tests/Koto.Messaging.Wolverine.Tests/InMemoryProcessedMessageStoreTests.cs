using AwesomeAssertions;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Koto.Messaging.Wolverine.Tests;

public sealed class InMemoryProcessedMessageStoreTests
{
    private static readonly Guid Holder = Guid.NewGuid();

    private static InMemoryProcessedMessageStore Store(TimeProvider time, Action<KotoWolverineOptions>? configure = null)
    {
        var options = new KotoWolverineOptions();
        configure?.Invoke(options);
        return new InMemoryProcessedMessageStore(Options.Create(options), time);
    }

    [Fact]
    public async Task A_claim_is_per_consumer()
    {
        var store = Store(TimeProvider.System);
        var id = Guid.NewGuid();

        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.Claimed);
        (await store.TryClaimAsync("wallet", id, Holder)).Should().Be(MessageClaim.Claimed);
        (await store.TryClaimAsync("mail", id, Guid.NewGuid())).Should().Be(MessageClaim.InProgress);

        await store.CompleteAsync("mail", id, Holder);
        (await store.TryClaimAsync("mail", id, Guid.NewGuid())).Should().Be(MessageClaim.AlreadyProcessed);
    }

    // probe4-consumer 3: two copies with one envelope id (a durable inbox recovered by another node while the first
    // still worked) both took the claim and did the work twice. A live claim — renewed three times per timeout — is not
    // taken over, even by its own holder; one without a renewal for half the timeout is (its release failed).
    [Fact]
    public async Task A_claim_of_the_same_holder_is_taken_over_only_when_it_is_not_renewed_for_half_the_timeout()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = Store(time, o => o.IdempotencyClaimTimeout = TimeSpan.FromMinutes(1));
        var id = Guid.NewGuid();

        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.Claimed);
        time.Advance(TimeSpan.FromSeconds(20));
        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.InProgress, "the claim is alive");
        await store.RenewAsync("mail", id, Holder);
        time.Advance(TimeSpan.FromSeconds(29));
        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.InProgress, "renewed 29 s ago");
        time.Advance(TimeSpan.FromSeconds(2));
        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.Claimed, "no renewal for half the timeout");
        (await store.TryClaimAsync("mail", id, Guid.NewGuid())).Should().Be(MessageClaim.InProgress, "another holder waits the whole timeout");
    }

    [Fact]
    public async Task A_released_claim_can_be_taken_again()
    {
        var store = Store(TimeProvider.System);
        var id = Guid.NewGuid();

        await store.TryClaimAsync("mail", id, Holder);
        await store.ReleaseAsync("mail", id, Holder);

        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task An_abandoned_claim_expires_after_the_claim_timeout()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = Store(time, o => o.IdempotencyClaimTimeout = TimeSpan.FromMinutes(1));
        var id = Guid.NewGuid();

        await store.TryClaimAsync("mail", id, Holder);
        time.Advance(TimeSpan.FromSeconds(61));

        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.Claimed);
    }

    [Fact]
    public async Task A_processed_entry_expires_after_the_window()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = Store(time, o => o.IdempotencyWindow = TimeSpan.FromHours(1));
        var id = Guid.NewGuid();

        await store.TryClaimAsync("mail", id, Holder);
        await store.CompleteAsync("mail", id, Holder);
        time.Advance(TimeSpan.FromHours(2));

        (await store.TryClaimAsync("mail", id, Holder)).Should().Be(MessageClaim.Claimed);
    }

    // runtime B7: entries were never removed, the store grew without a bound.
    [Fact]
    public async Task The_store_keeps_at_most_its_capacity_dropping_the_oldest()
    {
        var store = Store(TimeProvider.System, o => o.InMemoryStoreCapacity = 3);
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();

        foreach (var id in ids)
        {
            await store.TryClaimAsync("mail", id, Holder);
            await store.CompleteAsync("mail", id, Holder);
        }

        store.Count.Should().Be(3);
        (await store.TryClaimAsync("mail", ids[0], Holder)).Should().Be(MessageClaim.Claimed);
        (await store.TryClaimAsync("mail", ids[4], Holder)).Should().Be(MessageClaim.AlreadyProcessed);
    }
}
