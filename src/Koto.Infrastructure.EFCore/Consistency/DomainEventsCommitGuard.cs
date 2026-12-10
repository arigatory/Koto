using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Koto.Infrastructure.EFCore.Consistency;

/// <summary>
/// Refuses to commit a <see cref="KotoDbContext"/> transaction that would leave saved aggregates with unpublished
/// domain events (ADR-035, review N5). A Wolverine handler's commit takes them first (<see cref="KotoDomainEventScraper"/>),
/// the unit of work takes them before it saves; an explicit transaction around <c>SaveChanges</c> takes nobody's,
/// and without this guard it would commit the rows and lose the events without a word.
/// </summary>
internal sealed class DomainEventsCommitGuard : DbTransactionInterceptor
{
    public static readonly DomainEventsCommitGuard Instance = new();

    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        (eventData?.Context as KotoDbContext)?.EnsureNoDomainEventIsLeftBehind();
        return result;
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        (eventData?.Context as KotoDbContext)?.EnsureNoDomainEventIsLeftBehind();
        return ValueTask.FromResult(result);
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        (eventData?.Context as KotoDbContext)?.ForgetDomainEventsAwaitingCommit();

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        (eventData?.Context as KotoDbContext)?.ForgetDomainEventsAwaitingCommit();
        return Task.CompletedTask;
    }
}
