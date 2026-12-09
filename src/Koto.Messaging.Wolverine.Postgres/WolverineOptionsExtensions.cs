using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>Durable outbox following Koto conventions (PostgreSQL + EF Core).</summary>
public static class WolverineOptionsExtensions
{
    /// <summary>
    /// Full durable outbox setup: envelopes in the service's Postgres, the durable policy
    /// on all outgoing endpoints and integration with EF Core transactions.
    /// <para>
    /// Domain events take one road: <c>IUnitOfWork.CommitAsync</c> (<c>EfCoreUnitOfWork</c>) puts them into the outbox
    /// in the commit's transaction, whether the commit runs in the dispatcher's <c>TransactionBehavior</c> or in a
    /// Wolverine handler. Wolverine's own scraping (<c>PublishDomainEventsFromEntityFrameworkCore</c>) is not switched
    /// on: with it every event was delivered twice (ADR-030).
    /// </para>
    /// <para>
    /// Once the host has started, a check fails the start when a domain event of the service's aggregates has no
    /// handler (mark it <c>[NotPublished]</c> if nobody reacts to it) or when the scraping was switched on anyway.
    /// </para>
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

        // Every domain event has somewhere to go, and scraping is not switched on twice (checked once started).
        var registrations = options.Services;
        options.Services.AddSingleton<IHostedService>(sp => new DomainEventRoutesCheck(sp, registrations));
        return options;
    }
}
