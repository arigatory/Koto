using Shop.WithoutKoto.Domain;

namespace Shop.WithoutKoto.Api;

#region snippet:envelope
/// <summary>One response shape for every endpoint, so clients have a single thing to parse.</summary>
public sealed record Envelope(
    bool Success,
    object? Result,
    IReadOnlyList<EnvelopeError> Errors,
    string? CorrelationId,
    DateTimeOffset Timestamp);

public sealed record EnvelopeError(string Code, string Message, string? Field, IReadOnlyDictionary<string, object?> Details)
{
    public static EnvelopeError From(ShopException error) =>
        new(error.Code, error.Message, error.Field, error.Details);
}

public static class Reply
{
    public static IResult Ok(HttpContext http, object? result = null) =>
        Results.Json(new Envelope(true, result, [], http.CorrelationId(), http.Now()));

    public static Envelope Fail(HttpContext http, IEnumerable<EnvelopeError> errors) =>
        new(false, null, [.. errors], http.CorrelationId(), http.Now());

    public static string? CorrelationId(this HttpContext http) =>
        http.Items[CorrelationIdMiddleware.Key] as string;

    public static DateTimeOffset Now(this HttpContext http) =>
        http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
}
#endregion
