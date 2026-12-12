using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Koto.Api.AspNetCore;

/// <summary>DI registration helpers for <c>Koto.Api.AspNetCore</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="KotoApiOptions"/> (error → status classifier, guard mode), a
    /// <see cref="TimeProvider"/> for envelope timestamps (unless one is already registered) and the
    /// <see cref="EnrichmentGuard"/>, and makes request binding strict for Minimal APIs and MVC (<see cref="KotoJson"/>):
    /// a missing or <c>null</c> non-nullable value — in the body, the route, the query string or a header — is answered
    /// with <c>general.value.is-required</c> and its field, a value of the wrong type with <c>general.request.malformed</c>
    /// and its field — by MVC's invalid-model-state response, and for Minimal APIs by <c>app.UseKotoErrorResponses()</c>
    /// (binding failures are thrown to it: <see cref="RouteHandlerOptions.ThrowOnBadRequest"/>).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional customization, e.g. <c>o =&gt; o.Map("payments.gateway.failed", 502)</c>.</param>
    public static IServiceCollection AddKotoAspNetCore(
        this IServiceCollection services,
        Action<KotoApiOptions>? configure = null)
    {
        var builder = services.AddOptions<KotoApiOptions>();
        if (configure is not null)
            builder.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<EnrichmentGuard>();

        // PostConfigure: MVC's own set-up runs after this call when AddControllers() comes later.
        services.PostConfigure<Microsoft.AspNetCore.Http.Json.JsonOptions>(o => o.SerializerOptions.UseStrictBinding());
        services.PostConfigure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.PostConfigure<JsonOptions>(o => o.JsonSerializerOptions.UseStrictBinding());
        services.PostConfigure<ApiBehaviorOptions>(o => o.InvalidModelStateResponseFactory = KotoModelState.ToEnvelope);
        services.PostConfigure<MvcOptions>(o => o.ModelMetadataDetailsProviders.Add(new KotoBindingMetadata()));
        return services;
    }
}
