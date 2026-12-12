using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Strict binding of the values a Minimal API endpoint reads outside the body — route, query string, header: what a
/// failed bind answers, read from the endpoint's parameters (<see cref="IParameterBindingMetadata"/>) and the request,
/// never from the text of the exception. A non-optional value the request leaves out is
/// <c>general.value.is-required</c> bound to its field; a value that is there but does not parse is
/// <see cref="RequestIsMalformed"/> bound to its field.
/// </summary>
internal static class KotoParameters
{
    private static readonly ConcurrentDictionary<Type, MethodInfo?> Parsers = new();

    /// <summary>The errors of the request's values outside the body, or <c>null</c> when the parameters explain nothing.</summary>
    public static IReadOnlyList<EnrichedError>? ErrorsFor(HttpContext httpContext)
    {
        // The exception handler runs with the endpoint and the route values cleared; its feature keeps them.
        var failure = httpContext.Features.Get<IExceptionHandlerFeature>();
        if ((failure?.Endpoint ?? httpContext.GetEndpoint()) is not { } endpoint)
            return null;
        var request = httpContext.Request;
        var routeValues = failure?.RouteValues ?? request.RouteValues;
        var route = (endpoint as RouteEndpoint)?.RoutePattern;
        List<EnrichedError>? errors = null;
        foreach (var parameter in endpoint.Metadata.OfType<IParameterBindingMetadata>())
        {
            if (Source(parameter, route) is not { } source)
                continue;
            var values = source.Kind switch
            {
                Kind.Route => routeValues.TryGetValue(source.Name, out var value) && value is not null
                    ? Convert.ToString(value, CultureInfo.InvariantCulture)
                    : null,
                Kind.Query => request.Query.TryGetValue(source.Name, out var query) ? query.ToString() : null,
                _ => request.Headers.TryGetValue(source.Name, out var header) ? header.ToString() : null,
            };

            if (values is null)
            {
                if (!parameter.IsOptional)
                    (errors ??= []).Add(EnrichedError.From(new Errors.General.ValueIsRequired()) with { Field = source.Name });
                continue;
            }

            if (values.Length > 0 && !Parses(parameter.ParameterInfo.ParameterType, values))
                (errors ??= []).Add(KotoJson.Malformed(source.Name));
        }

        return errors;
    }

    private enum Kind { Route, Query, Header }

    // The field is the name the request spells; the envelope writes it in camelCase, as every field.
    private sealed record Place(Kind Kind, string Name);

    // Where the value of a parameter comes from, or null for the body, a service, the context and the like.
    private static Place? Source(IParameterBindingMetadata parameter, Microsoft.AspNetCore.Routing.Patterns.RoutePattern? route)
    {
        var info = parameter.ParameterInfo;
        var attributes = info.GetCustomAttributes(inherit: true);
        foreach (var attribute in attributes)
        {
            switch (attribute)
            {
                case IFromHeaderMetadata header:
                    return new Place(Kind.Header, header.Name ?? parameter.Name);
                case IFromRouteMetadata fromRoute:
                    return new Place(Kind.Route, fromRoute.Name ?? parameter.Name);
                case IFromQueryMetadata fromQuery:
                    return new Place(Kind.Query, fromQuery.Name ?? parameter.Name);
                case IFromBodyMetadata or IFromFormMetadata or IFromServiceMetadata:
                    return null;
            }
        }

        // Inferred: a simple value is read from the route when the template has it, otherwise from the query string.
        if (!parameter.HasTryParse)
            return null;
        return new Place(route?.GetParameter(parameter.Name) is not null ? Kind.Route : Kind.Query, parameter.Name);
    }

    private static bool Parses(Type type, string value)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
            return true;
        if (type.IsEnum)
            return Enum.TryParse(type, value, ignoreCase: true, out _);
        if (Parsers.GetOrAdd(type, ParserOf) is not { } parse)
            return true;
        var arguments = parse.GetParameters().Length == 3
            ? new object?[] { value, CultureInfo.InvariantCulture, null }
            : new object?[] { value, null };
        return parse.Invoke(null, arguments) is true;
    }

    // TryParse(string, IFormatProvider, out T) or TryParse(string, out T), as Minimal APIs look for them.
    private static MethodInfo? ParserOf(Type type)
    {
        var flags = BindingFlags.Public | BindingFlags.Static;
        return type.GetMethod("TryParse", flags, [typeof(string), typeof(IFormatProvider), type.MakeByRefType()])
            ?? type.GetMethod("TryParse", flags, [typeof(string), type.MakeByRefType()]);
    }
}
