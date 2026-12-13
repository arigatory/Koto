using FastEndpoints;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Base endpoint for queries: success answers 200 with the <typeparamref name="TResult"/> itself, a failure the
/// classified status (404 for <c>*.not-found</c>) with the Koto <see cref="App.Envelope{T}"/>. To a GET the success is
/// conditional (ADR-046): it carries an <c>ETag</c> and <c>Cache-Control: private, no-cache</c>, and a request whose
/// <c>If-None-Match</c> names that tag gets <c>304 Not Modified</c> without a body. Mark the endpoint
/// <c>[NoConditionalGet]</c> to turn that off; the whole service: <c>AddKotoApi(o =&gt; o.ConditionalGet = false)</c>.
/// Subclasses only implement <c>Configure</c>. Use <see cref="MappedQueryEndpoint{TRequest,TQuery,TResult}"/>
/// when the query carries server-derived parameters that must not be bound from the request.
/// </summary>
/// <typeparam name="TQuery">The query type; also used as the HTTP request model (bound from route/query params).</typeparam>
/// <typeparam name="TResult">The result type, the body of a success.</typeparam>
public abstract class QueryEndpoint<TQuery, TResult> : Endpoint<TQuery, TResult>
    where TQuery : notnull, App.IQuery<TResult>
{
    /// <summary>Dispatches the bound query; subclasses only implement <c>Configure</c>.</summary>
    public sealed override async Task HandleAsync(TQuery req, CancellationToken ct) =>
        await this.SendQueryResultAsync(await Resolve<App.ICqrsDispatcher>().QueryAsync<TResult>(req, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
}
