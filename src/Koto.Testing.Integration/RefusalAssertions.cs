using System.Text.Json;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using AwesomeAssertions.Primitives;
using Koto.Domain;
using Koto.Testing.Catalog;

namespace Koto.Testing.Integration;

/// <summary>Assertions on what a Koto service answered over HTTP.</summary>
public static class HttpResponseAssertionsExtensions
{
    /// <summary>Returns an assertions object for an HTTP <paramref name="response"/>.</summary>
    public static HttpResponseAssertions Should(this HttpResponseMessage response) =>
        new(response, AssertionChain.GetOrCreate());
}

/// <summary>
/// Names a refusal over HTTP the way <c>BeFailureWith&lt;T&gt;()</c> names a handler's: by the error type.
/// <see cref="ErrorCatalog.ShouldBeCovered"/> counts it, so an error only an endpoint answers is covered by its HTTP test.
/// </summary>
public sealed class HttpResponseAssertions(HttpResponseMessage response, AssertionChain chain)
    : ReferenceTypeAssertions<HttpResponseMessage, HttpResponseAssertions>(response, chain)
{
    /// <inheritdoc/>
    protected override string Identifier => "response";

    /// <summary>
    /// Asserts that the response is a refusal — a status that is not a success, with the envelope — whose first error has
    /// the code of <typeparamref name="TError"/>. <c>Which</c> is that error as JSON: <c>code</c>, <c>message</c>,
    /// <c>field</c>, <c>details</c>.
    /// </summary>
    public AndWhichConstraint<HttpResponseAssertions, JsonElement> BeRefusalWith<TError>(string because = "", params object[] becauseArgs)
        where TError : Error
    {
        var expected = $"{typeof(TError).Name} ({ErrorCatalog.CodeOf(typeof(TError))})";
        var status = (int)Subject.StatusCode;
        var first = Subject.IsSuccessStatusCode ? (JsonElement?)null : FirstError(Subject);
        var code = first is { } error && error.TryGetProperty("code", out var c) ? c.GetString() : null;

        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(!Subject.IsSuccessStatusCode)
            .FailWith("Expected response to be a refusal with " + expected + "{reason}, but it succeeded with " + status + ".")
            .Then
            .ForCondition(code is not null)
            .FailWith("Expected response to be a refusal with " + expected + "{reason}, but " + status + " has no envelope with errors.")
            .Then
            .ForCondition(code == ErrorCatalog.CodeOf(typeof(TError)))
            .FailWith("Expected response to be a refusal with " + expected + "{reason}, but its first error is " + code + " (" + status + ").");
        return new AndWhichConstraint<HttpResponseAssertions, JsonElement>(this, first.GetValueOrDefault());
    }

    // The envelope's first error, or null when the body is not an envelope with errors.
    private static JsonElement? FirstError(HttpResponseMessage response)
    {
        response.Content.LoadIntoBufferAsync().GetAwaiter().GetResult();
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("errors", out var errors)
                   && errors.ValueKind == JsonValueKind.Array
                   && errors.GetArrayLength() > 0
                ? errors[0].Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
