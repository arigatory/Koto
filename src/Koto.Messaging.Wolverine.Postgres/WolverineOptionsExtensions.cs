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
        return options;
    }
}
