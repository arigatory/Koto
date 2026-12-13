using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Turns the conditional GET off for one endpoint (ADR-046): its answer carries no <c>ETag</c> of Koto's and is sent as
/// it is written, without being held in memory first. For an answer that is large or streamed, or that must not be
/// kept by the client at all. On a FastEndpoints endpoint class, an MVC action or controller, or in the metadata of a
/// Minimal API route (<c>.WithMetadata(new NoConditionalGetAttribute())</c>). The whole service:
/// <see cref="KotoApiOptions.ConditionalGet"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class NoConditionalGetAttribute : Attribute;

/// <summary>
/// The conditional GET (ADR-046). A success with a body answered to a GET is collected instead of sent, named by a
/// weak <c>ETag</c> (SHA-256 of its bytes, the first 16 of them) and sent with <c>Cache-Control: private, no-cache</c>;
/// when <c>If-None-Match</c> of the request names the same tag, the answer is <c>304 Not Modified</c> without the body.
/// Koto.Api.FastEndpoints calls <see cref="AppliesTo"/> and <see cref="SendAsync"/> (InternalsVisibleTo): they change
/// only together with it, and every Koto package of a service is of one version.
/// </summary>
internal static class ConditionalGet
{
    private const string PrivateAndChecked = "private, no-cache";

    /// <summary>
    /// Whether the answer to this request is conditional: a GET of a routed endpoint that is not marked
    /// <see cref="NoConditionalGetAttribute"/>, in a service that did not turn it off, with nothing sent yet. Outside a
    /// routed request (a unit test over a bare <c>HttpContext</c>) it is not.
    /// </summary>
    public static bool AppliesTo(HttpContext httpContext) =>
        HttpMethods.IsGet(httpContext.Request.Method)
        && httpContext.GetEndpoint() is { } endpoint
        && endpoint.Metadata.GetMetadata<NoConditionalGetAttribute>() is null
        && !httpContext.Response.HasStarted
        && httpContext.RequestServices is not null
        && httpContext.GetKotoApiOptions().ConditionalGet;

    /// <summary>
    /// Runs <paramref name="write"/>, which writes the success into the response, and sends what it wrote with its tag,
    /// or 304 without it. Whatever <paramref name="write"/> answered that is not a plain 200 with a body is sent as it
    /// is; an exception leaves the response untouched, for whoever answers it.
    /// </summary>
    public static async Task SendAsync(HttpContext httpContext, Func<Task> write)
    {
        var response = httpContext.Response;
        var sent = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await write().ConfigureAwait(false);
            // What was written through the pipe of the response reaches the buffer.
            await response.BodyWriter.FlushAsync(httpContext.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            response.Body = sent;
        }

        var body = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        var headers = response.Headers;
        // Only a plain success with a body is named; a tag the endpoint gave itself is the endpoint's business.
        if (response.StatusCode == StatusCodes.Status200OK && body.Length > 0 && !headers.ContainsKey(HeaderNames.ETag))
        {
            var tag = TagOf(body.Span);
            headers.ETag = tag.ToString();
            if (!headers.ContainsKey(HeaderNames.CacheControl))
                headers.CacheControl = PrivateAndChecked;

            if (Names(httpContext.Request, tag))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                response.ContentLength = null;
                headers.Remove(HeaderNames.ContentType);
                return;
            }
        }

        if (body.Length == 0)
            return;
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, httpContext.RequestAborted).ConfigureAwait(false);
    }

    // Weak: a proxy that compresses the answer changes its bytes and not its meaning, and If-None-Match compares
    // tags weakly anyway.
    private static EntityTagHeaderValue TagOf(ReadOnlySpan<byte> body)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(body, hash);
        return new EntityTagHeaderValue($"\"{Base64Url.EncodeToString(hash[..16])}\"", isWeak: true);
    }

    private static bool Names(HttpRequest request, EntityTagHeaderValue tag)
    {
        foreach (var asked in request.GetTypedHeaders().IfNoneMatch)
        {
            if (asked.Equals(EntityTagHeaderValue.Any) || asked.Compare(tag, useStrongComparison: false))
                return true;
        }

        return false;
    }

    /// <summary>
    /// <c>Ok&lt;T&gt;</c> answered to a GET: the same value and status, sent through <see cref="SendAsync"/>.
    /// </summary>
    internal sealed class OkResult<T>(Microsoft.AspNetCore.Http.HttpResults.Ok<T> ok)
        : IResult, IStatusCodeHttpResult, IValueHttpResult, IValueHttpResult<T>
    {
        public T? Value => ok.Value;

        object? IValueHttpResult.Value => ok.Value;

        public int? StatusCode => ok.StatusCode;

        public Task ExecuteAsync(HttpContext httpContext) => SendAsync(httpContext, () => ok.ExecuteAsync(httpContext));
    }

    /// <summary>
    /// <c>OkObjectResult</c> answered to a GET: still an <see cref="OkObjectResult"/> for the filters of MVC, sent
    /// through <see cref="SendAsync"/>.
    /// </summary>
    internal sealed class OkActionResult(object? value) : OkObjectResult(value)
    {
        public override Task ExecuteResultAsync(ActionContext context) =>
            SendAsync(context.HttpContext, () => base.ExecuteResultAsync(context));
    }
}
