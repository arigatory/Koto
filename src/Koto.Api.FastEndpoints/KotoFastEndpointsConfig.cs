using FastEndpoints;
using FluentValidation.Results;
using Koto.Api.AspNetCore;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Api.FastEndpoints.Middleware;
using Koto.Application;
using Koto.Domain;
using Koto.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System.Text.Json;

namespace Koto.Api.FastEndpoints;

/// <summary>Makes FastEndpoints' own error responses (binding and validator failures) use the Koto <see cref="Envelope{T}"/>.</summary>
public static partial class KotoFastEndpointsConfig
{
    /// <summary>
    /// <c>UseFastEndpoints</c> with the Koto envelope applied to binding and validator failures
    /// (<see cref="ApplyKotoEnvelope"/>), commands without a body (<see cref="AllowParameterlessRequests"/>) and strict
    /// binding (<see cref="UseStrictBinding"/>); <paramref name="configure"/> runs afterwards for further customization.
    /// An <see cref="EndpointOptions.Configurator"/> the host assigns there runs after Koto's own, it does not replace it.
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
            KeepKotoDefaults(config);
        });
    }

    /// <summary>
    /// <c>MapFastEndpoints</c> with the same Koto set-up as <see cref="UseKotoFastEndpoints"/> — for hosts that map endpoints through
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
            KeepKotoDefaults(config);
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
    /// The second part goes through <see cref="EndpointOptions.Configurator"/>; <see cref="UseKotoFastEndpoints"/> keeps it
    /// when the host assigns a configurator of its own.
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
    /// <c>int Quantity</c>, an element of <c>List&lt;string&gt;</c> — left out of the body or sent as <c>null</c> is answered
    /// with 400 and <c>general.value.is-required</c> bound to the field, before the command is dispatched;
    /// <c>string? Note</c> may be absent. A value this request carries in the route (<c>POST /orders/{orderId}/cancel</c>)
    /// or the query string (<c>POST /search?dryRun=true</c>), and a property with a FastEndpoints binding attribute
    /// (<c>[FromClaim]</c>, <c>[FromHeader]</c>, <c>[QueryParam]</c>…), is not required in the body. A body that cannot
    /// be read answers as in every Koto host (<see cref="KotoJson.ErrorsFor(System.Text.Json.JsonException)"/>). An empty
    /// body with <c>Content-Type: application/json</c> where none is expected — a GET, HEAD, DELETE or OPTIONS, a request
    /// whose every property comes from the route or the query string — reads as an empty object, so the route and the
    /// query string decide. Responses are not affected.
    /// </summary>
    public static Config UseStrictBinding(this Config config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var serializer = config.Serializer;
        var lenient = serializer.Options.TypeInfoResolver;
        serializer.Options.UseStrictBinding(HasBindingAttribute);
        var strict = serializer.Options.TypeInfoResolver;
        var relaxed = new System.Collections.Concurrent.ConcurrentDictionary<(Type, string), JsonSerializerOptions>();

        serializer.RequestDeserializer = async (request, type, context, ct) =>
        {
            var names = BoundOutsideTheBody(request, type);
            var options = context?.Options ?? serializer.Options;
            if (context is null && names is { Count: > 0 })
            {
                // A copy per request type and set of names: the names are the type's own properties, so few.
                options = relaxed.GetOrAdd((type, string.Join(',', names)), _ =>
                {
                    var copy = new JsonSerializerOptions(serializer.Options)
                    {
                        TypeInfoResolver = ReferenceEquals(serializer.Options.TypeInfoResolver, strict)
                            ? lenient
                            : serializer.Options.TypeInfoResolver,
                    };
                    return copy.UseStrictBinding((declaring, property) =>
                        HasBindingAttribute(declaring, property) || (declaring == type && names.Contains(property)));
                });
            }

            // A client that sends "Content-Type: application/json" on every request (a fetch helper) sends it on a GET
            // and on a command with nothing in the body too: no body there is an empty object, and the strict binding
            // of the route and the query string answers the rest.
            if (ExpectsNoBody(request, type, names) && await IsEmptyAsync(request, ct).ConfigureAwait(false))
                return JsonSerializer.Deserialize("{}", type, options);
            return await NotNull(request.ReadFromJsonAsync(type, options, ct)).ConfigureAwait(false);
        };
        config.Binding.JsonExceptionTransformer = exception =>
        {
            var errors = KotoJson.ErrorsFor(exception);
            return new ValidationFailure(errors[0].Field ?? string.Empty, errors[0].Message) { CustomState = errors };
        };
        return config;
    }

    // A GET, HEAD, DELETE or OPTIONS, or a request type whose every property comes from the route or the query string.
    private static bool ExpectsNoBody(HttpRequest request, Type type, SortedSet<string>? boundElsewhere) =>
        HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsDelete(request.Method)
        || HttpMethods.IsOptions(request.Method)
        || Settable.GetOrAdd(type, SettableProperties).All(property => boundElsewhere?.Contains(property) == true);

    private static async ValueTask<bool> IsEmptyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is { } length)
            return length == 0;
        if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>() is { CanHaveBody: false })
            return true;
        // A body of unknown length (chunked): look at its first byte and put it back.
        request.EnableBuffering();
        var first = new byte[1];
        var read = await request.Body.ReadAsync(first, ct).ConfigureAwait(false);
        request.Body.Position = 0;
        return read == 0;
    }

    // The JSON literal null reads as no request at all; FastEndpoints would make an empty one and fill it from the
    // route, past every check of the type. It is a body that cannot be read, as in Minimal APIs.
    private static async ValueTask<object?> NotNull(ValueTask<object?> reading) =>
        await reading.ConfigureAwait(false) ?? throw new JsonException("The request body is null.");

    private static readonly HashSet<string> BindingAttributes = new(StringComparer.Ordinal)
    {
        "RouteParamAttribute", "QueryParamAttribute", "FromClaimAttribute", "FromHeaderAttribute",
        "HasPermissionAttribute", "FormFieldAttribute", "FromFormAttribute",
    };

    internal static bool HasBindingAttribute(Type type, string property) =>
        type.GetProperty(property)?.GetCustomAttributes(inherit: true)
            .Any(a => a.GetType().Namespace == "FastEndpoints" && BindingAttributes.Contains(a.GetType().Name)) == true;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string[]> Settable = new();

    // FastEndpoints fills properties from the route and the query string after the body, by name: the names this
    // request carries there, as the request type spells them, in a stable order.
    private static SortedSet<string>? BoundOutsideTheBody(HttpRequest request, Type type)
    {
        if (request.RouteValues.Count == 0 && request.Query.Count == 0)
            return null;
        SortedSet<string>? names = null;
        foreach (var property in Settable.GetOrAdd(type, SettableProperties))
        {
            if (request.RouteValues.ContainsKey(property) || request.Query.ContainsKey(property))
                (names ??= new SortedSet<string>(StringComparer.Ordinal)).Add(property);
        }

        return names;
    }

    private static string[] SettableProperties(Type type) =>
        type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanWrite && p.Name != "EqualityContract")
            .Select(p => p.Name)
            .ToArray();

    // EndpointOptions.Configurator has no public getter; the one field that holds it, found by its type.
    private static readonly System.Reflection.FieldInfo? ConfiguratorField = typeof(EndpointOptions)
        .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
        .Where(f => f.FieldType == typeof(Action<EndpointDefinition>))
        .ToArray() is [var single] ? single : null;

    // A configurator the host assigned in configure runs after Koto's, instead of replacing it.
    private static void KeepKotoDefaults(Config config)
    {
        Action<EndpointDefinition> koto = ApplyKotoDefaults;
        if (ConfiguratorField?.GetValue(config.Endpoints) is not Action<EndpointDefinition> host)
        {
            config.Endpoints.Configurator = koto;
            return;
        }

        if (host == koto)
            return;
        config.Endpoints.Configurator = definition =>
        {
            ApplyKotoDefaults(definition);
            host(definition);
        };
    }

    // The per-endpoint part of AllowParameterlessRequests, and what a Koto endpoint declares it answers (ADR-041):
    // the result itself with 200, or 204 without a value; a failure the envelope — binding (400) and the unexpected
    // (500) can happen at every endpoint, the other classes depend on the use case.
    private static void ApplyKotoDefaults(EndpointDefinition definition)
    {
        if (HasNothingToReadFromBody(definition))
            definition.Description(builder => builder.ClearDefaultAccepts());
        if (definition.ReqDtoType != typeof(EmptyRequest))
            definition.PreProcessors(Order.Before, new RequiredWithoutBody());
        if (!IsKotoEndpoint(definition.EndpointType))
            return;
        // [NoConditionalGet] on the endpoint class reaches the request as metadata of its route (ADR-046).
        if (definition.EndpointType.GetCustomAttributes(typeof(NoConditionalGetAttribute), inherit: true) is [NoConditionalGetAttribute off, ..])
            definition.Description(builder => builder.WithMetadata(off));
        definition.Description(builder =>
        {
            builder.ClearDefaultProduces(StatusCodes.Status200OK, StatusCodes.Status204NoContent, StatusCodes.Status400BadRequest);
            if (definition.ResDtoType == typeof(object))
                builder.Produces(StatusCodes.Status204NoContent);
            else
                builder.Produces(StatusCodes.Status200OK, definition.ResDtoType, "application/json");
            builder.Produces(StatusCodes.Status400BadRequest, typeof(Envelope<object?>), "application/json")
                .Produces(StatusCodes.Status500InternalServerError, typeof(Envelope<object?>), "application/json");
        });
    }

    // CommandEndpoint, QueryEndpoint and the mapped ones.
    private static bool IsKotoEndpoint(Type? type)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (type.IsGenericType && type.Namespace == typeof(QueryEndpoint<,>).Namespace)
                return true;
        }

        return false;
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
    /// (<c>validation.not-empty.failed</c>); a body that cannot be read carries the errors of
    /// <see cref="KotoJson.ErrorsFor(System.Text.Json.JsonException)"/>, and a route or query value FastEndpoints could not
    /// convert is <see cref="RequestIsMalformed"/>. Every error is bound to its property.
    /// </summary>
    public static Envelope<object?> BuildErrorEnvelope(List<ValidationFailure> failures, HttpContext httpContext, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(failures);
        ArgumentNullException.ThrowIfNull(httpContext);
        var errors = failures.SelectMany(ToErrors).ToArray();
        return Envelope.Fail(errors, httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current);
    }

    private static IEnumerable<EnrichedError> ToErrors(ValidationFailure failure) =>
        failure.CustomState is IReadOnlyList<EnrichedError> several ? several : [ToError(failure)];

    private static EnrichedError ToError(ValidationFailure failure)
    {
        var field = string.IsNullOrEmpty(failure.PropertyName) ? null : failure.PropertyName;
        // Without a code it is FastEndpoints' own binding failure: a route or query value not of its type.
        if (failure.CustomState is null && string.IsNullOrEmpty(failure.ErrorCode))
            return EnrichedError.From(new RequestIsMalformed("The value is not of the expected type.")) with { Field = field };
        var error = EnrichedError.From(failure.CustomState as Error ?? new ValidationRuleFailed(failure.ErrorCode, failure.ErrorMessage));
        return error.Field is null && field is not null ? error with { Field = field } : error;
    }
}
