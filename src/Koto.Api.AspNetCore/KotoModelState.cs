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
    /// strict binding found missing becomes <c>general.value.is-required</c> with its field, any other binding failure
    /// <see cref="RequestIsMalformed"/> with its field.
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
                if (KotoJson.MissingValues(message, key) is { } missing)
                {
                    errors.AddRange(missing);
                    continue;
                }

                var field = key.StartsWith("$.", StringComparison.Ordinal) ? key[2..] : key.TrimStart('$');
                var malformed = EnrichedError.From(new RequestIsMalformed(string.IsNullOrEmpty(message)
                    ? "The request could not be read."
                    : message));
                errors.Add(string.IsNullOrEmpty(field) ? malformed : malformed with { Field = field });
            }
        }

        var httpContext = context.HttpContext;
        var envelope = Envelope.Fail(errors.Count > 0 ? errors : [EnrichedError.From(new RequestIsMalformed("The request could not be read."))],
            httpContext.GetKotoTimeProvider().GetUtcNow(), correlationId: null);
        return new ObjectResult(envelope) { StatusCode = StatusCodes.Status400BadRequest };
    }
}

/// <summary>The request could not be read: malformed JSON, a value of the wrong type.</summary>
/// <param name="Message">What the reader reported.</param>
public sealed record RequestIsMalformed(string Message) : Error("general.request.malformed", Message);
