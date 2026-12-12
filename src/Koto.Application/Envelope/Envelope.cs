using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// The shape of an answer: <c>{ success, result, errors, correlationId, timestamp }</c>. On HTTP it is the body of a
/// refusal only — a success there is the result itself, the status tells them apart (ADR-041); the HTTP layers send
/// refusals as <c>Envelope&lt;object?&gt;</c>, so <c>result</c> is <c>null</c> whatever the result type. On a typed
/// transport without a status (a SignalR hub method, a Kafka reply) it is the whole answer, and <c>success</c> is the
/// discriminator clients branch on.
/// </summary>
/// <typeparam name="T">The result type (<see cref="object"/> for void results and failures).</typeparam>
/// <param name="Success"><c>true</c> when the operation succeeded.</param>
/// <param name="Result">The value on success; <c>null</c> on failure.</param>
/// <param name="Errors">All errors on failure; empty on success.</param>
/// <param name="CorrelationId">Correlation identifier of the request, when known.</param>
/// <param name="Timestamp">UTC time the response was produced.</param>
public sealed record Envelope<T>(
    bool Success,
    T? Result,
    IReadOnlyList<EnvelopeError> Errors,
    string? CorrelationId,
    DateTimeOffset Timestamp);

/// <summary>Factories for <see cref="Envelope{T}"/>.</summary>
public static class Envelope
{
    private static readonly IReadOnlyList<EnvelopeError> NoErrors = [];

    /// <summary>A successful envelope carrying <paramref name="result"/>. Results without a value go through <c>AppResult.ToEnvelope()</c>.</summary>
    public static Envelope<T> Ok<T>(T result, DateTimeOffset timestamp, string? correlationId = null) =>
        new(true, result, NoErrors, correlationId, timestamp);

    /// <summary>A failed envelope; its result is <c>null</c>. Used for every refusal on HTTP (binding errors, unhandled exceptions and answers no endpoint wrote included).</summary>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static Envelope<object?> Fail(IReadOnlyList<EnrichedError> errors, DateTimeOffset timestamp, string? correlationId = null) =>
        new(false, null, ToWire(errors), correlationId, timestamp);

    /// <summary>
    /// Converts an application result into a typed envelope — for typed transports such as SignalR hub
    /// methods or Kafka replies. On failure <c>result</c> is <c>default</c>: <c>null</c> for reference types;
    /// a struct result (e.g. <see cref="Guid"/>) serializes as its default value there, so prefer reference
    /// DTOs for typed-transport results. HTTP does not use it: a success there is the result itself.
    /// </summary>
    public static Envelope<T> ToEnvelope<T>(this AppResult<T> result, DateTimeOffset timestamp, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsSuccess
            ? Ok(result.Value, timestamp, correlationId)
            : new Envelope<T>(false, default, ToWire(result.Errors), correlationId, timestamp);
    }

    /// <summary>Converts an application result without a value into an envelope whose result is <c>null</c>.</summary>
    public static Envelope<object?> ToEnvelope(this AppResult result, DateTimeOffset timestamp, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsSuccess
            ? new Envelope<object?>(true, null, NoErrors, correlationId, timestamp)
            : Fail(result.Errors, timestamp, correlationId);
    }

    private static IReadOnlyList<EnvelopeError> ToWire(IReadOnlyList<EnrichedError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
            throw new ArgumentException("A failed envelope requires at least one error.", nameof(errors));
        return errors.Select(EnvelopeError.From).ToArray();
    }
}
