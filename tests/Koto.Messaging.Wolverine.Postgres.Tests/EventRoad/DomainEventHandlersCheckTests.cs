using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

namespace Koto.Messaging.Wolverine.Postgres.Tests.EventRoad;

// Handlers of ParcelShipped that change a second aggregate. Not named *Handler: only the test that needs one includes it.

/// <summary>The skill's recipe written literally: loads, changes, and nothing commits (reprobe-b N1).</summary>
public static class ParcelShippedLabeller
{
    public static async Task Handle(ParcelShipped shipped, IRepository<Parcel, ParcelId> parcels, CancellationToken ct)
    {
        if (await parcels.GetByIdAsync(shipped.ParcelId, ct) is { } parcel)
            parcels.Delete(parcel);
    }
}

/// <summary>The same under Wolverine's transaction.</summary>
public static class TransactionalParcelShippedLabeller
{
    [global::Wolverine.Attributes.Transactional(typeof(ParcelDb))]
    public static async Task Handle(ParcelShipped shipped, IRepository<Parcel, ParcelId> parcels, CancellationToken ct)
    {
        if (await parcels.GetByIdAsync(shipped.ParcelId, ct) is { } parcel)
            parcels.Delete(parcel);
    }
}

/// <summary>The same with its own commit.</summary>
public static class CommittingParcelShippedLabeller
{
    public static async Task Handle(
        ParcelShipped shipped, IRepository<Parcel, ParcelId> parcels, IUnitOfWork unitOfWork, CancellationToken ct)
    {
        if (await parcels.GetByIdAsync(shipped.ParcelId, ct) is { } parcel)
            parcels.Delete(parcel);
        await unitOfWork.CommitAsync(ct);
    }
}

/// <summary>A class handler that takes the unit of work in its constructor and never commits.</summary>
public sealed class ParcelShippedArchiver(IUnitOfWork unitOfWork)
{
    public IUnitOfWork UnitOfWork { get; } = unitOfWork;

    public void Handle(ParcelShipped shipped) => Deliveries.Record("archived:" + shipped.Label);
}

/// <summary>
/// Re-review reprobe-b N1 (Б3): a domain event handler that takes a repository or the unit of work and commits nothing
/// lost its change without a word. It now stops the start and points to <see cref="DomainEventHandler{TEvent}"/>.
/// </summary>
public sealed class DomainEventHandlersCheckTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private async Task<Exception?> StartAsync(Action<global::Wolverine.WolverineOptions> configure)
    {
        var database = await postgres.CreateDatabaseAsync("b3_" + Guid.NewGuid().ToString("N")[..8]);
        return await Record.ExceptionAsync(async () =>
        {
            using var host = await OutboxHost.StartAsync(database, configure);
            await host.StopAsync();
        });
    }

    [Fact]
    public async Task A_domain_event_handler_with_a_repository_and_no_commit_stops_the_start()
    {
        var failure = await StartAsync(opts => opts.Discovery.IncludeType(typeof(ParcelShippedLabeller)));

        failure.Should().NotBeNull();
        failure!.ToString().Should().Contain(nameof(ParcelShippedLabeller)).And.Contain("DomainEventHandler<ParcelShipped>");
    }

    [Fact]
    public async Task A_handler_that_takes_the_unit_of_work_in_its_constructor_and_never_commits_stops_the_start()
    {
        var failure = await StartAsync(opts => opts.Discovery.IncludeType(typeof(ParcelShippedArchiver)));

        failure.Should().NotBeNull();
        failure!.ToString().Should().Contain(nameof(ParcelShippedArchiver)).And.Contain("IUnitOfWork");
    }

    [Fact]
    public async Task A_handler_under_Wolverines_transaction_starts()
    {
        (await StartAsync(opts => opts.Discovery.IncludeType(typeof(TransactionalParcelShippedLabeller)))).Should().BeNull();
    }

    [Fact]
    public async Task A_handler_under_AutoApplyTransactions_starts()
    {
        (await StartAsync(opts =>
        {
            opts.Discovery.IncludeType(typeof(ParcelShippedLabeller));
            opts.Policies.AutoApplyTransactions();
        })).Should().BeNull();
    }

    [Fact]
    public async Task A_handler_that_commits_its_unit_of_work_starts()
    {
        (await StartAsync(opts => opts.Discovery.IncludeType(typeof(CommittingParcelShippedLabeller)))).Should().BeNull();
    }
}
