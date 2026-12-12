using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Koto.Api.AspNetCore;

/// <summary>MVC's invalid model state as the Koto <see cref="Envelope{T}"/> (400).</summary>
public static class KotoModelState
{
    /// <summary>
    /// The <see cref="ApiBehaviorOptions.InvalidModelStateResponseFactory"/> <c>AddKotoAspNetCore</c> installs: a value
    /// strict binding found missing — in the body, the route, the query string or a header — becomes
    /// <c>general.value.is-required</c> with its field, a value of the wrong type <see cref="RequestIsMalformed"/> with its
    /// field, a body that is not JSON <see cref="RequestIsMalformed"/> without one
    /// (<see cref="KotoJson.ErrorsFor(System.Text.Json.JsonException)"/>).
    /// </summary>
    public static IActionResult ToEnvelope(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        // A body that failed to read also leaves "The command field is required." under the parameter's name;
        // the serializer's entries ("$", "$.name") say what was wrong.
        var bodyFailed = context.ModelState.Keys.Any(k => k.StartsWith('$'));
        var bodyParameters = context.ActionDescriptor.Parameters
            .Where(p => p.BindingInfo?.BindingSource == BindingSource.Body)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var errors = new List<EnrichedError>();
        foreach (var (key, entry) in context.ModelState)
        {
            if (entry.Errors.Count == 0 || (bodyFailed && bodyParameters.Contains(key)))
                continue;
            if (key.StartsWith('$'))
            {
                // The body: the same answers as FastEndpoints and Minimal APIs give.
                foreach (var error in entry.Errors)
                    errors.AddRange(KotoJson.ErrorsFor(error.Exception?.Message ?? error.ErrorMessage, key));
                continue;
            }

            // A route, query, header or form value, one answer per value: none was sent (a non-nullable one, strict
            // binding), or it is not of its type ("abc" for an int). The model state says which: what the client attempted.
            var field = string.IsNullOrEmpty(key) ? null : key;
            errors.Add(string.IsNullOrEmpty(entry.AttemptedValue) && field is not null && !bodyParameters.Contains(key)
                ? EnrichedError.From(new Errors.General.ValueIsRequired()) with { Field = field }
                : KotoJson.Malformed(field));
        }

        var httpContext = context.HttpContext;
        var envelope = Envelope.Fail(errors.Count > 0 ? errors : [KotoJson.Malformed(field: null)],
            httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current);
        return new ObjectResult(envelope) { StatusCode = StatusCodes.Status400BadRequest };
    }
}
