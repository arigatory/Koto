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
    /// strict binding found missing becomes <c>general.value.is-required</c> with its field, a value of the wrong type
    /// <see cref="RequestIsMalformed"/> with its field, a body that is not JSON <see cref="RequestIsMalformed"/> without one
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
            if (bodyFailed && bodyParameters.Contains(key))
                continue;
            foreach (var error in entry.Errors)
            {
                var message = error.Exception?.Message ?? error.ErrorMessage;
                if (key.StartsWith('$'))
                {
                    // The body: the same answers as FastEndpoints and Minimal APIs give.
                    errors.AddRange(KotoJson.ErrorsFor(message, key));
                    continue;
                }

                // A route, query or form value that is not of its type ("abc" for an int).
                errors.Add(KotoJson.Malformed(string.IsNullOrEmpty(key) ? null : key));
            }
        }

        var httpContext = context.HttpContext;
        var envelope = Envelope.Fail(errors.Count > 0 ? errors : [KotoJson.Malformed(field: null)],
            httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current);
        return new ObjectResult(envelope) { StatusCode = StatusCodes.Status400BadRequest };
    }
}
