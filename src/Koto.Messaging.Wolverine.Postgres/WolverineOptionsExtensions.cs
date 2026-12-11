using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>Durable outbox following Koto conventions (PostgreSQL + EF Core).</summary>
public static class WolverineOptionsExtensions
{
    /// <summary>
    /// Full durable outbox setup: envelopes in the service's Postgres, the durable policy on all outgoing endpoints and
    /// integration with EF Core transactions. The unit of work (<c>EfCoreUnitOfWork</c>) writes the integration events of
    /// a command into the outbox in its transaction; Wolverine sends them after the commit (ADR-030). Domain events do
    /// not travel: their handlers run inside the commit (ADR-040).
    /// </summary>
    /// <param name="options">The Wolverine options.</param>
    /// <param name="postgresConnectionString">Connection string to the service's database.</param>
    public static WolverineOptions UseKotoDurableOutbox(
        this WolverineOptions options,
        string postgresConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postgresConnectionString);

        options.PersistMessagesWithPostgresql(postgresConnectionString);
        // Wolverine's tables are the library's, not the domain's: built on start in every environment (ADR-030 §8).
        options.AutoBuildMessageStorageOnStartup = JasperFx.AutoCreate.CreateOrUpdate;
        options.Policies.UseDurableOutboxOnAllSendingEndpoints();
        options.UseEntityFrameworkCoreTransactions();
        return options;
    }
}
