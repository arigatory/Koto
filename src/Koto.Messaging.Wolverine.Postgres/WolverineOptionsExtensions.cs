using Koto.Domain;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>Durable outbox following Koto conventions (PostgreSQL + EF Core).</summary>
public static class WolverineOptionsExtensions
{
    /// <summary>
    /// Full durable outbox setup: envelopes in the service's Postgres, the durable policy
    /// on all outgoing endpoints, integration with EF Core transactions, and automatic scraping
    /// of domain events from aggregates on saves inside Wolverine handlers.
    /// (Saves from ordinary code publish events through <c>EfCoreUnitOfWork</c> —
    /// see Koto.Infrastructure.EFCore, ADR-022.)
    /// </summary>
    /// <param name="options">The Wolverine options.</param>
    /// <param name="postgresConnectionString">Connection string to the service's database.</param>
    public static WolverineOptions UseKotoDurableOutbox(
        this WolverineOptions options,
        string postgresConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postgresConnectionString);

        options.PersistMessagesWithPostgresql(postgresConnectionString);
        options.Policies.UseDurableOutboxOnAllSendingEndpoints();
        options.UseEntityFrameworkCoreTransactions();
        options.PublishDomainEventsFromEntityFrameworkCore<IHasDomainEvents, IDomainEvent>(
            e => e.DomainEvents);
        return options;
    }
}
