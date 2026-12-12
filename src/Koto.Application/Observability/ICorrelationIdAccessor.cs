namespace Koto.Application;

/// <summary>
/// Read access to the current correlation id for components that take it from DI
/// (the outgoing HTTP handler of <c>Koto.Infrastructure.Http</c>, your own adapters).
/// The default <see cref="CorrelationIdAccessor"/> reads <see cref="CorrelationContext.Current"/>.
/// </summary>
public interface ICorrelationIdAccessor
{
    /// <summary>The correlation id of the current work, or <c>null</c>.</summary>
    string? CorrelationId { get; }
}

/// <summary>Reads <see cref="CorrelationContext.Current"/>. Koto packages register it with <c>TryAdd</c>.</summary>
public sealed class CorrelationIdAccessor : ICorrelationIdAccessor
{
    /// <inheritdoc/>
    public string? CorrelationId => CorrelationContext.Current;
}
