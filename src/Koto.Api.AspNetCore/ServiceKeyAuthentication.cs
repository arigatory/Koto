using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Koto.Api.AspNetCore;

/// <summary>Options for the <c>ServiceKey</c> scheme (service-to-service authentication with a symmetric key).</summary>
public sealed class ServiceKeyAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>Name of the header that carries the key. Defaults to <c>X-Service-Key</c>.</summary>
    public string HeaderName { get; set; } = "X-Service-Key";

    /// <summary>The expected key (the environment's symmetric secret).</summary>
    public string ApiKey { get; set; } = "";
}

/// <summary>
/// The <c>ServiceKey</c> authentication scheme: internal (service-to-service) endpoints are
/// protected by a symmetric key from a header. The client side is configured by
/// <c>AddServiceHttpClient(..., o => o.ApiKey = ...)</c> from Koto.Infrastructure.Http.
/// The principal gets the <c>Service</c> role claim — use <c>Roles("Service")</c>.
/// </summary>
public sealed class ServiceKeyAuthenticationHandler(
    IOptionsMonitor<ServiceKeyAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<ServiceKeyAuthenticationOptions>(options, logger, encoder)
{
    /// <summary>The scheme name.</summary>
    public const string SchemeName = "ServiceKey";

    /// <inheritdoc/>
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (string.IsNullOrEmpty(Options.ApiKey))
            return Task.FromResult(AuthenticateResult.Fail("ServiceKey is not configured"));

        if (!Request.Headers.TryGetValue(Options.HeaderName, out var provided))
            return Task.FromResult(AuthenticateResult.NoResult());

        var expected = Encoding.UTF8.GetBytes(Options.ApiKey);
        var actual = Encoding.UTF8.GetBytes(provided.ToString());
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            return Task.FromResult(AuthenticateResult.Fail("Invalid service key"));

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "service"), new Claim(ClaimTypes.Role, "Service")],
            SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

/// <summary>Registration of the <c>ServiceKey</c> scheme.</summary>
public static class ServiceKeyAuthenticationExtensions
{
    /// <summary>Adds the <c>ServiceKey</c> scheme to the existing authentication.</summary>
    public static AuthenticationBuilder AddServiceKey(
        this AuthenticationBuilder builder,
        string apiKey,
        string headerName = "X-Service-Key") =>
        builder.AddScheme<ServiceKeyAuthenticationOptions, ServiceKeyAuthenticationHandler>(
            ServiceKeyAuthenticationHandler.SchemeName,
            o =>
            {
                o.ApiKey = apiKey;
                o.HeaderName = headerName;
            });
}
