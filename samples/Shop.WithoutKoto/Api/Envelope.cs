using Shop.WithoutKoto.Domain;

namespace Shop.WithoutKoto.Api;

#region snippet:envelope
/// <summary>One shape for every refusal, so clients have a single thing to parse; a success is the result itself.</summary>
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
    public static IResult Ok(object result) => Results.Ok(result);

    public static IResult NoContent() => Results.NoContent();

    public static Envelope Fail(HttpContext http, IEnumerable<EnvelopeError> errors) =>
        new(false, null, [.. errors], http.CorrelationId(), http.Now());

    public static string? CorrelationId(this HttpContext http) =>
        http.Items[CorrelationIdMiddleware.Key] as string;

    public static DateTimeOffset Now(this HttpContext http) =>
        http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
}
#endregion
