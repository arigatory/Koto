using Koto.Application;

namespace Koto.Infrastructure.Http;

/// <summary>
/// Delegating handler that sends the current correlation id (<see cref="ICorrelationIdAccessor"/>, by default
/// <see cref="CorrelationContext.Current"/>) as the <c>X-Correlation-ID</c> request header. The W3C
/// <c>traceparent</c> header is added by .NET's HttpClient instrumentation itself.
/// </summary>
public sealed class CorrelationIdHandler : DelegatingHandler
{
    private readonly ICorrelationIdAccessor _accessor;

    /// <summary>Initializes a new <see cref="CorrelationIdHandler"/>.</summary>
    public CorrelationIdHandler(ICorrelationIdAccessor accessor)
    {
        _accessor = accessor;
    }

    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_accessor.CorrelationId is { } correlationId && !request.Headers.Contains("X-Correlation-ID"))
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);

        return base.SendAsync(request, cancellationToken);
    }
}
