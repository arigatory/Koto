using Microsoft.Extensions.Http.Resilience;

namespace Koto.Infrastructure.Http;

/// <summary>Options for a typed client for service-to-service calls.</summary>
public sealed class ServiceHttpClientOptions
{
    /// <summary>Name of the service-to-service key header. Defaults to <c>X-Service-Key</c>.</summary>
    public string ApiKeyHeaderName { get; set; } = ServiceAuthDefaults.HeaderName;

    /// <summary>
    /// Symmetric service-to-service key. When set, it is added to every request of the client;
    /// the receiving side validates it with the <c>ServiceKey</c> scheme
    /// (<c>AddServiceKey</c> from Koto.Api.AspNetCore).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Adjusts the standard resilience after Koto's defaults are applied (see <c>AddServiceHttpClient</c>):
    /// attempt timeout 3 s, total timeout 10 s, 3 retries from 200 ms with exponential back-off, POST, PUT,
    /// PATCH and DELETE retried only with an <see cref="IdempotencyKey"/>.
    /// </summary>
    public Action<HttpStandardResilienceOptions>? Resilience { get; set; }
}

/// <summary>Shared constants for service-to-service authentication (client and server use the same values).</summary>
public static class ServiceAuthDefaults
{
    /// <summary>Default header name.</summary>
    public const string HeaderName = "X-Service-Key";

    /// <summary>Name of the authentication scheme on the receiving side.</summary>
    public const string Scheme = "ServiceKey";
}

/// <summary>Adds the service-to-service key to every outgoing request of the typed client.</summary>
public sealed class ServiceKeyHandler(string headerName, string apiKey) : DelegatingHandler
{
    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove(headerName);
        request.Headers.Add(headerName, apiKey);
        return base.SendAsync(request, cancellationToken);
    }
}
