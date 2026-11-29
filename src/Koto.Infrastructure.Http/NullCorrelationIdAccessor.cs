namespace Koto.Infrastructure.Http;

/// <summary>
/// Default implementation: no correlation (the header is not added).
/// Registered through TryAdd in <c>AddServiceHttpClient</c> — the application can
/// replace it with its own (e.g. a bridge to the Koto.Api.AspNetCore CorrelationContext).
/// </summary>
public sealed class NullCorrelationIdAccessor : ICorrelationIdAccessor
{
    /// <inheritdoc/>
    public string? GetCorrelationId() => null;
}
