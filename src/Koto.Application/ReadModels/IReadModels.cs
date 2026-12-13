namespace Koto.Application;

/// <summary>
/// Asks for read models to be refreshed when the command commits (ADR-045). A command's handler or a domain event
/// handler that changed something a read model shows names the projection and the key:
/// <code>
/// public sealed class RefreshTheCustomersOrders(IReadModels readModels) : IDomainEventHandler&lt;OrderPlacedDomainEvent&gt;
/// {
///     public Task&lt;AppResult&gt; HandleAsync(OrderPlacedDomainEvent placed, CancellationToken ct)
///     {
///         readModels.Refresh&lt;CustomerOrdersProjection, CustomerId&gt;(placed.CustomerId);
///         return Task.FromResult(AppResult.Ok);
///     }
/// }
/// </code>
/// The call reads and writes nothing. The commit runs each projection that was asked for once, with all its keys,
/// after the last domain event handler and in the same transaction; asking for a key twice costs one refresh. What an
/// attempt of a command asked for dies with the attempt: a repeat after a lost race asks again. Scoped, registered by
/// <c>AddKotoApplication</c>.
/// </summary>
public interface IReadModels
{
    /// <summary>Asks for the row of <paramref name="key"/> to be refreshed by <typeparamref name="TProjection"/> at the commit.</summary>
    /// <typeparam name="TProjection">The projection, as it is registered: its class, or an interface of the application it implements.</typeparam>
    /// <typeparam name="TKey">The key of its read model.</typeparam>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TProjection"/> is not registered; a projection asks for a refresh while the read models of
    /// the commit are being refreshed; or the refresh is asked for where no commit would run it: in the flow of a
    /// command outside its transaction (a pipeline behavior before <c>TransactionBehavior</c>, a consumer's
    /// <c>ToCommandAsync</c>), or after the read models of the commit were refreshed.
    /// </exception>
    void Refresh<TProjection, TKey>(TKey key)
        where TProjection : IReadModelProjection<TKey>
        where TKey : notnull;
}
