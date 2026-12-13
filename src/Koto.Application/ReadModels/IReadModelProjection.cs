namespace Koto.Application;

/// <summary>
/// Keeps a read model: the answer of a query, stored ready, one row or document per <typeparamref name="TKey"/>
/// (ADR-045). <see cref="RefreshAsync"/> builds the rows of the given keys again from the state as it is now and
/// writes them; a key whose source is gone loses its row.
/// <code>
/// public sealed class CustomerOrdersProjection(IOrderRepository orders, ICustomerOrdersStore store)
///     : IReadModelProjection&lt;CustomerId&gt;
/// {
///     public async Task&lt;AppResult&gt; RefreshAsync(IReadOnlyCollection&lt;CustomerId&gt; customers, CancellationToken ct)
///     {
///         foreach (var customer in customers)
///             store.Save(CustomerOrders.Of(customer, await orders.OfCustomerAsync(customer, ct)));
///         return AppResult.Ok;
///     }
/// }
/// </code>
/// It runs in the transaction of the command, once per commit, after the last domain event handler: whoever changed
/// something the read model shows asked for the refresh (<see cref="IReadModels"/>), however many times, and the
/// projection gets every key of the commit in one call. It sees the changes of the command as a domain event handler
/// does, and the unit of work saves what it wrote with the command: all of it or nothing. A failed result or an
/// exception refuses the whole command.
/// <para>
/// A projection only reads and writes its read model. It does not change aggregates (a domain event raised while the
/// projections run stops the commit), does not ask for a refresh, does not send commands and does not call other
/// systems. Koto's units of work let one command at a time refresh a key: a second command waits for the first to
/// commit and then reads what it left, so a row never misses a change made at the same time.
/// </para>
/// <para>
/// <c>AddKotoApplication</c> finds projections in the scanned assemblies; several projections of one commit run in the
/// order of their full type names.
/// </para>
/// </summary>
/// <typeparam name="TKey">
/// What a row of the read model is kept for: an id, a string, a record of them. A value: equal keys are one key, and
/// its <c>ToString()</c> (taken in the invariant culture) tells two keys apart.
/// </typeparam>
public interface IReadModelProjection<TKey>
    where TKey : notnull
{
    /// <summary>
    /// Builds and writes the rows of <paramref name="keys"/> (each key once): <c>AppResult.Ok</c>, or the errors that
    /// refuse the command.
    /// </summary>
    Task<AppResult> RefreshAsync(IReadOnlyCollection<TKey> keys, CancellationToken ct);
}
