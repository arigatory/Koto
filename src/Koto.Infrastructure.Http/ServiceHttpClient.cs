using System.Net;
using System.Text.Json;
using Koto.Application;
using Koto.Domain;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Koto.Infrastructure.Http;

/// <summary>
/// Abstract base for typed HTTP clients that call other services (anti-corruption layer).
/// Inherit and inject <see cref="HttpClient"/> to implement the <c>IXxxService</c> interfaces
/// defined in the Application layer.
/// </summary>
public abstract class ServiceHttpClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The codes a Koto service writes for a refusal no endpoint wrote (authentication, routing, rate limiter, exception
    /// handler: <c>UseKotoErrorResponses</c> in Koto.Api.AspNetCore). They tell about this service's call, not about its
    /// client, so such an envelope goes through <see cref="MapErrorResponse"/> by its status, like an answer without one.
    /// </summary>
    public static readonly IReadOnlySet<string> CodesReadByStatus = new HashSet<string>(StringComparer.Ordinal)
    {
        "general.request.unauthorized", "general.request.forbidden", "general.route.not-found", "general.method.not-allowed",
        "general.media-type.unsupported", "general.request.rate-limited", "general.request.refused", "general.server.internal-error",
    };

    /// <summary>The underlying <see cref="HttpClient"/> configured via DI.</summary>
    protected HttpClient Http { get; }

    /// <summary>Initializes a new <see cref="ServiceHttpClient"/>.</summary>
    protected ServiceHttpClient(HttpClient http)
    {
        Http = http;
    }

    /// <summary>
    /// Sends a request and reads its response into a domain <see cref="Result{T}"/>:
    /// <c>return await ReadResultAsync&lt;PaymentId&gt;(Http.PostAsJsonAsync("/charges", body, ct), ct);</c>.
    /// A Koto <see cref="Envelope{T}"/> body is unwrapped: its result on success, its errors as
    /// <see cref="RemoteError"/>s on failure — except a refusal no endpoint wrote (<see cref="CodesReadByStatus"/>),
    /// which is mapped by its status. Any other body is deserialized as <typeparamref name="T"/> on a
    /// success status, or mapped through <see cref="MapErrorResponse"/> otherwise. A transport failure (timeout,
    /// open circuit, refused connection) is a failed result too (<see cref="HttpErrors"/>), not an exception;
    /// only the cancellation of <paramref name="ct"/> is thrown.
    /// </summary>
    /// <param name="sending">The call in flight, e.g. <c>Http.GetAsync(uri, ct)</c>.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    protected async Task<Result<T>> ReadResultAsync<T>(Task<HttpResponseMessage> sending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sending);
        var received = await ReceiveAsync(sending, ct).ConfigureAwait(false);
        if (received.Failure is { } failure)
            return failure;

        using var response = received.Response!;
        var body = received.Body!;

        if (TryReadEnvelope<T>(body, out var envelope) && !NoEndpointWrote(envelope.Errors))
        {
            if (!envelope.Success)
                return Result<T>.Failure(envelope.Errors.Select(RemoteError.From));
            return envelope.Result is null
                ? Result<T>.Failure(new HttpErrors.ResponseEmpty())
                : Result<T>.Success(envelope.Result);
        }

        if (response.IsSuccessStatusCode)
        {
            if (string.IsNullOrWhiteSpace(body))
                return new HttpErrors.ResponseEmpty();
            return JsonSerializer.Deserialize<T>(body, Json) is { } value
                ? Result<T>.Success(value)
                : new HttpErrors.ResponseEmpty();
        }

        return MapErrorResponse(response, body);
    }

    /// <summary>
    /// Sends a request that returns no value and reads its response into a domain <see cref="Result"/>:
    /// <c>return await ReadResultAsync(Http.PostAsync($"/charges/{id}/refund", null, ct), ct);</c>.
    /// A Koto envelope body is unwrapped: success, or its errors as <see cref="RemoteError"/>s. Without an
    /// envelope a success status is <see cref="Result.Ok"/> and any other status goes through
    /// <see cref="MapErrorResponse"/>. Transport failures are failed results, as in
    /// <see cref="ReadResultAsync{T}(Task{HttpResponseMessage}, CancellationToken)"/>.
    /// </summary>
    /// <param name="sending">The call in flight, e.g. <c>Http.DeleteAsync(uri, ct)</c>.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    protected async Task<Result> ReadResultAsync(Task<HttpResponseMessage> sending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sending);
        var received = await ReceiveAsync(sending, ct).ConfigureAwait(false);
        if (received.Failure is { } failure)
            return failure;

        using var response = received.Response!;
        var body = received.Body!;

        if (TryReadEnvelope<object?>(body, out var envelope) && !NoEndpointWrote(envelope.Errors))
        {
            return envelope.Success
                ? Result.Ok
                : Result.Failure(envelope.Errors.Select(RemoteError.From));
        }

        return response.IsSuccessStatusCode ? Result.Ok : MapErrorResponse(response, body);
    }

    /// <summary>
    /// Maps a non-success HTTP response without a Koto envelope to an <see cref="Error"/>
    /// (see <see cref="HttpErrors"/>). The body is not copied into the error: it is the other service's internals (an
    /// HTML page, a stack trace) and would reach this service's clients. A 400/422 without an envelope means this
    /// service sent a request the other one refused, which is not its client's fault: it is
    /// <see cref="HttpErrors.UpstreamFailed"/> (502), not a 400. Override to read a remote format you know and map
    /// it to errors of your own catalog.
    /// </summary>
    protected virtual Error MapErrorResponse(HttpResponseMessage response, string? body)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound => new HttpErrors.ResourceNotFound(),
            HttpStatusCode.Conflict => new HttpErrors.ResourceConflict(),
            HttpStatusCode.TooManyRequests => new HttpErrors.RateLimited(RetryAfterSeconds(response)),
            HttpStatusCode.ServiceUnavailable => new HttpErrors.UpstreamUnavailable((int)response.StatusCode),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => new HttpErrors.UpstreamTimeout((int)response.StatusCode),
            var status => new HttpErrors.UpstreamFailed((int)status),
        };
    }

    private static async Task<Received> ReceiveAsync(Task<HttpResponseMessage> sending, CancellationToken ct)
    {
        HttpResponseMessage? response = null;
        try
        {
            response = await sending.ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new Received(response, body, null);
        }
        catch (Exception ex) when (TransportFailure(ex, ct) is { } failure)
        {
            response?.Dispose();
            return new Received(null, null, failure);
        }
    }

    private static Error? TransportFailure(Exception exception, CancellationToken ct) => exception switch
    {
        _ when ct.IsCancellationRequested => null,
        TimeoutRejectedException => new HttpErrors.UpstreamTimeout(null),
        BrokenCircuitException => new HttpErrors.UpstreamUnavailable(null),
        HttpRequestException => new HttpErrors.UpstreamUnavailable(null),
        // HttpClient.Timeout surfaces as a cancellation the caller did not ask for.
        OperationCanceledException => new HttpErrors.UpstreamTimeout(null),
        _ => null,
    };

    private static int? RetryAfterSeconds(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return delay is { } d ? (int)Math.Max(0, Math.Ceiling(d.TotalSeconds)) : null;
    }

    private sealed record Received(HttpResponseMessage? Response, string? Body, Error? Failure);

    private static bool NoEndpointWrote(IReadOnlyList<EnvelopeError> errors) =>
        errors is [var only] && CodesReadByStatus.Contains(only.Code);

    private static bool TryReadEnvelope<T>(string body, out Envelope<T> envelope)
    {
        envelope = null!;
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart()[0] != '{')
            return false;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetProperty(root, "success", out var success)
                || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !TryGetProperty(root, "errors", out var errors)
                || errors.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            envelope = JsonSerializer.Deserialize<Envelope<T>>(body, Json)!;
            return envelope is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
