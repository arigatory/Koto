using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Koto.Testing.Integration;

/// <summary>
/// Test authentication scheme: claims arrive in the
/// <c>X-Test-UserId</c> / <c>X-Test-Role</c> headers — no real IdP is started in integration
/// tests. Registration: <see cref="HeaderTestAuthExtensions.AddHeaderTestAuthentication"/>.
/// </summary>
public sealed class HeaderTestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "Test";

    /// <summary>Header with the user id (Guid).</summary>
    public const string UserIdHeader = "X-Test-UserId";

    /// <summary>Header with the role (optional).</summary>
    public const string RoleHeader = "X-Test-Role";

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserIdHeader, out var userId))
            return Task.FromResult(AuthenticateResult.NoResult());

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
        };
        if (Request.Headers.TryGetValue(RoleHeader, out var role))
            claims.Add(new Claim(ClaimTypes.Role, role.ToString()));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(principal, SchemeName)));
    }
}

/// <summary>Registration of the test scheme and client helpers.</summary>
public static class HeaderTestAuthExtensions
{
    /// <summary>
    /// Replaces the host's authentication with the test scheme (call it in
    /// <c>WithWebHostBuilder(b =&gt; b.ConfigureServices(...))</c>): the scheme is registered
    /// and made the default on top of the production code's settings.
    /// </summary>
    public static IServiceCollection AddHeaderTestAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication(HeaderTestAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>(
                HeaderTestAuthHandler.SchemeName, _ => { });
        services.PostConfigureAll<AuthenticationOptions>(o =>
        {
            o.DefaultAuthenticateScheme = HeaderTestAuthHandler.SchemeName;
            o.DefaultChallengeScheme = HeaderTestAuthHandler.SchemeName;
        });
        return services;
    }

    /// <summary>Sets the test user (and optionally a role) on the client.</summary>
    public static HttpClient WithTestUser(this HttpClient client, Guid userId, string? role = null)
    {
        client.DefaultRequestHeaders.Remove(HeaderTestAuthHandler.UserIdHeader);
        client.DefaultRequestHeaders.Add(HeaderTestAuthHandler.UserIdHeader, userId.ToString());
        client.DefaultRequestHeaders.Remove(HeaderTestAuthHandler.RoleHeader);
        if (role is not null)
            client.DefaultRequestHeaders.Add(HeaderTestAuthHandler.RoleHeader, role);
        return client;
    }
}
