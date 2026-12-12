using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Parcels;
using Wolverine;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

/// <summary>
/// Runtime B1 and B2 of the 2026-12 review, after ADR-040: a domain event is handled in the transaction of its command
/// (here by publishing an integration event), and an integration event leaves the service with the commit, once, never
/// without it.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class ExactlyOnceDeliveryTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>, IAsyncLifetime
{
    private IHost _plain = null!;
    private string _plainDb = "";

    public async Task InitializeAsync()
    {
        _plainDb = await postgres.CreateDatabaseAsync("plain_" + Guid.NewGuid().ToString("N")[..8]);
        _plain = await OutboxHost.StartAsync(_plainDb);
    }

    public async Task DisposeAsync()
    {
        await _plain.StopAsync();
        _plain.Dispose();
    }

    private static string NewLabel() => Guid.NewGuid().ToString("N");

    [Fact]
    public async Task The_integration_event_a_domain_event_handler_publishes_leaves_once_with_the_commit()
    {
        var label = NewLabel();

        (await OutboxHost.SendAsync(_plain, new ShipParcelCommand(label))).IsSuccess.Should().BeTrue();

        (await Deliveries.SettleAsync("shipped:" + label)).Should().Be(1);
    }

    [Fact]
    public async Task An_integration_event_of_a_command_that_failed_does_not_leave_the_service()
    {
        var label = NewLabel();

        (await OutboxHost.SendAsync(_plain, new AnnounceParcelCommand(label, Fail: true))).IsFailure.Should().BeTrue();

        (await Deliveries.SettleAsync("integration:" + label, expectAny: false)).Should().Be(0);
        Deliveries.Of("shipped:" + label).Should().Be(0, "the domain event handler's integration event rolled back with the command");
        (await OutboxHost.CountParcelsAsync(_plainDb, label)).Should().Be(0);
    }

    [Fact]
    public async Task An_integration_event_of_a_command_that_succeeded_leaves_once_with_the_commit()
    {
        var label = NewLabel();

        (await OutboxHost.SendAsync(_plain, new AnnounceParcelCommand(label, Fail: false))).IsSuccess.Should().BeTrue();

        (await Deliveries.SettleAsync("integration:" + label)).Should().Be(1);
        (await OutboxHost.CountParcelsAsync(_plainDb, label)).Should().Be(1);
    }

    // Probe-b I3: an in-process subscriber gets the same retries as a Kafka consumer instead of dead letter at once.
    [Fact]
    public async Task An_in_process_subscriber_that_fails_twice_is_retried_and_succeeds()
    {
        var label = NewLabel();

        await _plain.MessageBus().PublishAsync(new FlakyParcelNote(label));

        (await Deliveries.SettleAsync("flaky:" + label)).Should().Be(1);
    }
}

internal static class HostExtensions
{
    public static IMessageBus MessageBus(this IHost host) =>
        (IMessageBus)host.Services.GetService(typeof(IMessageBus))!;
}
