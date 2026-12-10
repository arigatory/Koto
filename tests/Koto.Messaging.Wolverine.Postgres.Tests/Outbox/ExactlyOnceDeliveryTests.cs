using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

/// <summary>
/// Runtime B1 and B2 of the 2026-12 review: a domain event reaches its in-process handler exactly once on every
/// road a Koto service commits by, and an integration event leaves the service with the commit, never without it.
/// </summary>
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
    public async Task A_command_through_the_dispatcher_delivers_its_domain_event_once()
    {
        var label = NewLabel();

        (await OutboxHost.SendAsync(_plain, new ShipParcelCommand(label))).IsSuccess.Should().BeTrue();

        (await Deliveries.SettleAsync("domain:" + label)).Should().Be(1);
    }

    [Fact]
    public async Task A_wolverine_handler_that_commits_delivers_its_domain_event_once()
    {
        var label = NewLabel();

        await _plain.MessageBus().InvokeAsync(new ShipParcelMessage(label));

        (await Deliveries.SettleAsync("domain:" + label)).Should().Be(1);
    }

    [Fact]
    public async Task A_wolverine_handler_under_the_transactional_middleware_delivers_its_domain_event_once()
    {
        var label = NewLabel();

        await _plain.MessageBus().InvokeAsync(new ShipParcelInTransactionMessage(label));

        (await Deliveries.SettleAsync("domain:" + label)).Should().Be(1);
    }

    [Fact]
    public async Task An_integration_event_of_a_command_that_failed_does_not_leave_the_service()
    {
        var label = NewLabel();

        (await OutboxHost.SendAsync(_plain, new AnnounceParcelCommand(label, Fail: true))).IsFailure.Should().BeTrue();

        (await Deliveries.SettleAsync("integration:" + label, expectAny: false)).Should().Be(0);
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

    [Fact]
    public async Task An_integration_event_published_in_a_wolverine_handler_leaves_once_with_the_commit()
    {
        var label = NewLabel();

        await _plain.MessageBus().InvokeAsync(new AnnounceParcelMessage(label));

        (await Deliveries.SettleAsync("integration:" + label)).Should().Be(1);
        (await Deliveries.SettleAsync("domain:" + label)).Should().Be(1);
    }

    [Fact]
    public async Task An_integration_event_published_in_a_handler_that_wolverine_commits_leaves_once_with_the_commit()
    {
        var label = NewLabel();

        await _plain.MessageBus().InvokeAsync(new AnnounceParcelInTransactionMessage(label));

        (await Deliveries.SettleAsync("integration:" + label)).Should().Be(1);
        (await Deliveries.SettleAsync("domain:" + label)).Should().Be(1);
        (await OutboxHost.CountParcelsAsync(_plainDb, label)).Should().Be(1);
    }

    // Runtime I9, probe-b I4/I5: a translator is found whatever its name and its event id is derived from the domain event.
    [Fact]
    public async Task A_translator_turns_the_domain_event_into_an_integration_event_with_a_derived_id()
    {
        var label = NewLabel();

        (await OutboxHost.SendAsync(_plain, new ShipParcelCommand(label))).IsSuccess.Should().BeTrue();

        (await Deliveries.SettleAsync("translated:" + label)).Should().Be(1);
        ParcelShippedIntegrationEventHandler.EventIds[label].Version.Should().Be(5);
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
