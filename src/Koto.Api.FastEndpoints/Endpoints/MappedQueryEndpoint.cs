using FastEndpoints;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Base endpoint for queries where the HTTP request DTO differs from the dispatched query.
/// Override <see cref="ToQuery"/> to build the query from the bound request <em>and</em> server-side
/// endpoint context (<c>User</c>, <c>Route&lt;T&gt;()</c>, headers) — e.g. a "get my …" query whose owner
/// id comes from the caller's claims rather than the request.
/// Success answers 200 with the <typeparamref name="TResult"/> itself (conditional to a GET, ADR-046); a failure the
/// envelope, as <see cref="QueryEndpoint{TQuery,TResult}"/>.
/// </summary>
/// <typeparam name="TRequest">The HTTP request model (what the client sends).</typeparam>
/// <typeparam name="TQuery">The dispatched query type.</typeparam>
/// <typeparam name="TResult">The result type, the body of a success.</typeparam>
public abstract class MappedQueryEndpoint<TRequest, TQuery, TResult> : Endpoint<TRequest, TResult>
    where TRequest : notnull
    where TQuery : notnull, App.IQuery<TResult>
{
    /// <summary>Builds the dispatched query from the bound request and endpoint context.</summary>
    protected abstract TQuery ToQuery(TRequest request);

    /// <inheritdoc/>
    public sealed override async Task HandleAsync(TRequest req, CancellationToken ct) =>
        await this.SendQueryResultAsync(await Resolve<App.ICqrsDispatcher>().QueryAsync<TResult>(ToQuery(req), ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
}
