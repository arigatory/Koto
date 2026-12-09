using FastEndpoints;
using FluentValidation.Results;
using Koto.Api.AspNetCore;
using Koto.Api.FastEndpoints.Middleware;
using Koto.Application;
using Koto.Domain;
using Koto.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Koto.Api.FastEndpoints;

/// <summary>Makes FastEndpoints' own error responses (binding and validator failures) use the Koto <see cref="Envelope{T}"/>.</summary>
public static partial class KotoFastEndpointsConfig
{
    /// <summary>
    /// <c>UseFastEndpoints</c> with the Koto envelope applied to binding and validator failures
    /// (<see cref="ApplyKotoEnvelope"/>), commands without a body (<see cref="AllowParameterlessRequests"/>) and strict
    /// binding (<see cref="UseStrictBinding"/>); <paramref name="configure"/> runs afterwards for further customization.
    /// </summary>
    public static IApplicationBuilder UseKotoFastEndpoints(this IApplicationBuilder app, Action<Config>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseFastEndpoints(config =>
        {
            config.ApplyKotoEnvelope();
            config.AllowParameterlessRequests();
            config.UseStrictBinding();
            configure?.Invoke(config);
        });
    }

    /// <summary>
    /// <c>MapFastEndpoints</c> with the Koto envelope applied — for hosts that map endpoints through
    /// <see cref="IEndpointRouteBuilder"/> (e.g. <c>app.UseEndpoints(e =&gt; e.MapKotoFastEndpoints())</c>).
    /// </summary>
    public static IEndpointRouteBuilder MapKotoFastEndpoints(this IEndpointRouteBuilder app, Action<Config>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.MapFastEndpoints(config =>
        {
            config.ApplyKotoEnvelope();
            config.AllowParameterlessRequests();
            config.UseStrictBinding();
            configure?.Invoke(config);
        });
    }

    /// <summary>
    /// Configures <see cref="Config.Errors"/> so that binding and validator failures are sent as a
    /// 400 <see cref="Envelope{T}"/> (<c>application/json</c>) instead of FastEndpoints' default error DTO.
    /// </summary>
    public static Config ApplyKotoEnvelope(this Config config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Errors.StatusCode = StatusCodes.Status400BadRequest;
        config.Errors.ContentType = "application/json";
        config.Errors.ProducesMetadataType = typeof(Envelope<object?>);
        config.Errors.ResponseBuilder = BuildErrorEnvelope;
        return config;
    }

    /// <summary>
    /// Lets a command or query without properties (<c>record GetHealthQuery : IQuery&lt;HealthDto&gt;</c>,
    /// <c>record RebuildIndexCommand : ICommand</c>) be the request model of a Koto endpoint. FastEndpoints
    /// rejects such DTOs by default, and it does so on the first request rather than at startup, so the
    /// endpoint answered 500 before the handler ran. Sets <see cref="EndpointOptions.AllowEmptyRequestDtos"/> and
    /// drops the default <c>application/json</c> requirement for endpoints with nothing to read from the body — a request
    /// without properties, or one whose properties all come from the route — so <c>POST /reset</c> and
    /// <c>POST /signals/{signalId}/approve</c> work without a body.
    /// The second part goes through <see cref="EndpointOptions.Configurator"/> — see <see cref="ApplyKotoDefaults"/>
    /// if the host sets a configurator of its own.
    /// </summary>
    public static Config AllowParameterlessRequests(this Config config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Endpoints.AllowEmptyRequestDtos = true;

        config.Endpoints.Configurator = ApplyKotoDefaults;
        return config;
    }

    /// <summary>
    /// Strict binding (<see cref="KotoJson"/>): a non-nullable property of the request — <c>string Reason</c>,
    /// <c>int Quantity</c> — left out of the body or sent as <c>null</c> is answered with 400 and
    /// <c>general.value.is-required</c> bound to the field, before the command is dispatched; <c>string? Note</c> may be
    /// absent. Properties filled from the route (<c>POST /orders/{orderId}/cancel</c>) or carrying a FastEndpoints
    /// binding attribute (<c>[FromClaim]</c>, <c>[FromHeader]</c>, <c>[QueryParam]</c>…) are not required in the body.
    /// Responses are not affected.
    /// </summary>
    public static Config UseStrictBinding(this Config config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Serializer.Options.UseStrictBinding(IsBoundElsewhere);
        config.Binding.JsonExceptionTransformer = exception =>
            KotoJson.MissingValues(exception) is { Count: > 0 } missing
                ? new ValidationFailure(missing[0].Field, missing[0].Message) { CustomState = missing }
                : new ValidationFailure(FieldOf(exception.Path), exception.InnerException?.Message ?? exception.Message);
        return config;
    }

    // "$.lines[0].sku" → "lines[0].sku"; "$" → "" (not bound to a field)
    private static string FieldOf(string? path) =>
        string.IsNullOrEmpty(path) || path == "$" ? string.Empty
        : path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path;

    // Route parameters of every endpoint, by request type: filled by ApplyKotoDefaults when endpoints are built,
    // read by the serializer when a request type is first deserialized (always later).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, HashSet<string>> RouteBound = new();

    private static readonly HashSet<string> BindingAttributes = new(StringComparer.Ordinal)
    {
        "RouteParamAttribute", "QueryParamAttribute", "FromClaimAttribute", "FromHeaderAttribute",
        "HasPermissionAttribute", "FormFieldAttribute", "FromFormAttribute",
    };

    private static bool IsBoundElsewhere(Type type, string property)
    {
        if (RouteBound.TryGetValue(type, out var names))
        {
            lock (names)
            {
                if (names.Contains(property))
                    return true;
            }
        }

        return type.GetProperty(property)?.GetCustomAttributes(inherit: true)
            .Any(a => a.GetType().Namespace == "FastEndpoints" && BindingAttributes.Contains(a.GetType().Name)) == true;
    }

    private static void RememberRouteParameters(EndpointDefinition definition)
    {
        if (definition.Routes is not { Length: > 0 } routes || definition.ReqDtoType == typeof(EmptyRequest))
            return;
        var names = RouteBound.GetOrAdd(definition.ReqDtoType, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (names)
        {
            foreach (var route in routes)
                names.UnionWith(RouteParameterNames(route));
        }
    }

    /// <summary>
    /// The per-endpoint part of <see cref="AllowParameterlessRequests"/> and <see cref="UseStrictBinding"/> (it records
    /// the route parameters a request type is filled from). <see cref="EndpointOptions.Configurator"/>
    /// holds a single action, so a host that assigns its own replaces Koto's — call this from that action
    /// (<c>c.Endpoints.Configurator = ep =&gt; { KotoFastEndpointsConfig.ApplyKotoDefaults(ep); ... }</c>) to keep both.
    /// </summary>
    public static void ApplyKotoDefaults(EndpointDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        RememberRouteParameters(definition);
        if (HasNothingToReadFromBody(definition))
            definition.Description(builder => builder.ClearDefaultAccepts());
    }

    // No body is expected when the request model has no bindable properties at all, or when every one of
    // them is filled from the route (POST /signals/{signalId}/approve with record ApproveSignalCommand(Guid SignalId)).
    // Such an endpoint must not demand "Content-Type: application/json".
    private static bool HasNothingToReadFromBody(EndpointDefinition definition)
    {
        if (definition.ReqDtoType == typeof(EmptyRequest))
            return false;

        var properties = definition.ReqDtoType
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanWrite && p.Name != "EqualityContract")
            .Select(p => p.Name)
            .ToArray();
        if (properties.Length == 0)
            return true;

        return definition.Routes is { Length: > 0 } routes
            && routes.All(route => properties.All(RouteParameterNames(route).Contains));
    }

    private static HashSet<string> RouteParameterNames(string route) =>
        RouteParameter().Matches(route)
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // {id}, {id:guid}, {id?}, {*path}, {**path}, {id=5} → "id" / "path"
    [System.Text.RegularExpressions.GeneratedRegex(@"\{\*{0,2}([A-Za-z_][A-Za-z0-9_]*)[^}]*\}")]
    private static partial System.Text.RegularExpressions.Regex RouteParameter();

    /// <summary>
    /// Maps FastEndpoints validation failures to an envelope: a failure carrying a Koto
    /// <see cref="Error"/> (or, from strict binding, several) in <see cref="ValidationFailure.CustomState"/> keeps its
    /// code, any other rule becomes <see cref="ValidationRuleFailed"/> with a code of its own
    /// (<c>validation.not-empty.failed</c>, <c>validation.binding.failed</c>); every error is bound to its property.
    /// </summary>
    public static Envelope<object?> BuildErrorEnvelope(List<ValidationFailure> failures, HttpContext httpContext, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(failures);
        ArgumentNullException.ThrowIfNull(httpContext);
        var errors = failures.SelectMany(ToErrors).ToArray();
        return Envelope.Fail(errors, httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current.Value);
    }

    private static IEnumerable<EnrichedError> ToErrors(ValidationFailure failure) =>
        failure.CustomState is IReadOnlyList<EnrichedError> several ? several : [ToError(failure)];

    private static EnrichedError ToError(ValidationFailure failure)
    {
        var field = string.IsNullOrEmpty(failure.PropertyName) ? null : failure.PropertyName;
        var error = EnrichedError.From(failure.CustomState as Error
            ?? new ValidationRuleFailed(
                string.IsNullOrEmpty(failure.ErrorCode) ? "binding" : failure.ErrorCode,
                failure.ErrorMessage));
        return error.Field is null && field is not null ? error with { Field = field } : error;
    }
}
