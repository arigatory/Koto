using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace Koto.Infrastructure.Http;

/// <summary>DI registration helpers for <c>Koto.Infrastructure.Http</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers a typed HTTP client with standard resilience (retry, circuit breaker, timeout)
    /// and optional correlation ID propagation. Defaults: attempt timeout 3 s, total timeout 10 s,
    /// 3 retries from 200 ms with exponential back-off; POST, PUT, PATCH and DELETE are retried only when
    /// the request carries an <see cref="IdempotencyKey"/>. Adjust with <see cref="ServiceHttpClientOptions.Resilience"/>.
    /// </summary>
    /// <typeparam name="TInterface">The application-layer service interface.</typeparam>
    /// <typeparam name="TImplementation">The HTTP client implementation.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">Named client identifier.</param>
    /// <param name="baseUrl">Base address for all requests.</param>
    public static IServiceCollection AddServiceHttpClient<TInterface, TImplementation>(
        this IServiceCollection services,
        string name,
        string baseUrl)
        where TInterface : class
        where TImplementation : ServiceHttpClient, TInterface
        => services.AddServiceHttpClient<TInterface, TImplementation>(name, baseUrl, configure: null);

    /// <summary>
    /// Registers a typed client with options — including the service-to-service key
    /// (<see cref="ServiceHttpClientOptions.ApiKey"/>), which the receiving side
    /// validates with the <c>ServiceKey</c> scheme (Koto.Api.AspNetCore).
    /// </summary>
    public static IServiceCollection AddServiceHttpClient<TInterface, TImplementation>(
        this IServiceCollection services,
        string name,
        string baseUrl,
        Action<ServiceHttpClientOptions>? configure)
        where TInterface : class
        where TImplementation : ServiceHttpClient, TInterface
    {
        var options = new ServiceHttpClientOptions();
        configure?.Invoke(options);

        // The library's one correlation context: X-Correlation-ID of the current request or message goes out as is.
        services.TryAddSingleton<ICorrelationIdAccessor, CorrelationIdAccessor>();
        services.AddTransient<CorrelationIdHandler>();

        var httpClientBuilder = services.AddHttpClient<TImplementation>(name, client =>
            {
                client.BaseAddress = new Uri(baseUrl);
            })
            .AddHttpMessageHandler<CorrelationIdHandler>();

        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            httpClientBuilder.AddHttpMessageHandler(
                () => new ServiceKeyHandler(options.ApiKeyHeaderName, options.ApiKey));
        }

        httpClientBuilder.AddStandardResilienceHandler(resilience =>
        {
            ApplyDefaults(resilience);
            options.Resilience?.Invoke(resilience);
        });

        services.AddScoped<TInterface>(sp => sp.GetRequiredService<TImplementation>());
        // A factory Wolverine 6 cannot inline: UseKotoInProcessMessaging reads this and lets a consumer resolve the
        // interface from the container, whichever of the two the service registers first.
        services.AddSingleton(new ServiceHttpClientRegistration(typeof(TInterface)));

        return services;
    }

    private static void ApplyDefaults(HttpStandardResilienceOptions resilience)
    {
        // A dependency that hangs must not hold the caller (and its open transaction) for long.
        resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(3);
        resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(10);
        resilience.Retry.Delay = TimeSpan.FromMilliseconds(200);

        // Repeating a POST (PUT, PATCH, DELETE) the server may already have applied can charge twice: only an idempotency key makes it safe.
        var isTransient = resilience.Retry.ShouldHandle;
        resilience.Retry.ShouldHandle = async args =>
            await isTransient(args).ConfigureAwait(false)
            && IdempotencyKey.IsRepeatable(args.Outcome.Result?.RequestMessage ?? args.Context.GetRequestMessage());
    }
}

/// <summary>
/// The interface of a client registered by <c>AddServiceHttpClient</c>. Read by name by Koto.Messaging.Wolverine, which
/// does not reference this package.
/// </summary>
internal sealed record ServiceHttpClientRegistration(Type Interface);
