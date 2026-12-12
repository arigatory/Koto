using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using AwesomeAssertions;
using FastEndpoints;
using FluentValidation;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using App = Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Koto.Api.FastEndpoints.Tests;

public sealed record ShelfDto(Guid Id, string Name);

public sealed record GetShelfQuery(Guid Id) : IQuery<ShelfDto>;

public sealed class GetShelfEndpoint : QueryEndpoint<GetShelfQuery, ShelfDto>
{
    public override void Configure()
    {
        Get("/shelves/{id}");
        AllowAnonymous();
    }
}

public sealed record CloseShelfCommand(Guid Id, string Reason) : App.ICommand;

public sealed class CloseShelfValidator : Validator<CloseShelfCommand>
{
    public CloseShelfValidator() => RuleFor(x => x.Reason).MaximumLength(10);
}

public sealed class CloseShelfEndpoint : CommandEndpoint<CloseShelfCommand>
{
    public override void Configure()
    {
        Post("/shelves/{id}/close");
        AllowAnonymous();
    }
}

public sealed record SecretQuery : IQuery<string>;

public sealed class SecretEndpoint : QueryEndpoint<SecretQuery, string>
{
    public override void Configure()
    {
        Get("/secret");
        Roles("admin");
    }
}

public sealed record LimitedQuery : IQuery<string>;

public sealed class LimitedEndpoint : QueryEndpoint<LimitedQuery, string>
{
    public override void Configure()
    {
        Get("/limited");
        AllowAnonymous();
        Options(builder => builder.RequireRateLimiting("one"));
    }
}

/// <summary>A refusal with details, as in the ADR-041 example.</summary>
public sealed record CancellationWindowClosed(DateTimeOffset ClosedAt)
    : Error("shop.order.cancellation-window-closed", "It is too late to cancel this order.");

/// <summary>Signs in whoever sends <c>X-User</c>; <c>X-Role</c> gives the role.</summary>
public sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "header";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers["X-User"].FirstOrDefault() is not { } user)
            return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ClaimTypes.Name, user) };
        if (Request.Headers["X-Role"].FirstOrDefault() is { } role)
            claims.Add(new Claim(ClaimTypes.Role, role));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Name)));
    }
}

/// <summary>
/// ADR-041, section 6: on HTTP a success is the result itself (204 without a value), and every failure — whoever
/// produced it: the handler, binding, a validator, an exception, authentication, routing, the rate limiter — is the
/// one envelope. The host is a real one, with authentication, authorization, rate limiting and routing.
/// </summary>
public class HttpAnswersTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 31, 0, TimeSpan.Zero);

    private static readonly string[] EnvelopeKeys = ["success", "result", "errors", "correlationId", "timestamp"];

    private static async Task<IHost> StartAsync(ICqrsDispatcher dispatcher) =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
                    services.AddRouting();
                    services.AddAuthentication(HeaderAuthentication.Name)
                        .AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>(HeaderAuthentication.Name, null);
                    services.AddAuthorization();
                    services.AddRateLimiter(limiter =>
                    {
                        limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                        limiter.AddFixedWindowLimiter("one", window =>
                        {
                            window.PermitLimit = 1;
                            window.Window = TimeSpan.FromHours(1);
                            window.QueueLimit = 0;
                        });
                    });
                    services.AddKotoApi();
                    services.AddFastEndpoints(o => o.Assemblies = [typeof(HttpAnswersTests).Assembly]);
                    services.AddScoped(_ => dispatcher);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    app.UseRouting();
                    app.UseRateLimiter();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/not-modified", () => Results.StatusCode(StatusCodes.Status304NotModified)).AllowAnonymous();
                        endpoints.MapKotoFastEndpoints();
                    });
                }))
            .StartAsync();

    private static ICqrsDispatcher Dispatcher() => Substitute.For<ICqrsDispatcher>();

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> EnvelopeOf(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        var body = await response.Content.ReadAsStringAsync();
        var root = JsonDocument.Parse(body).RootElement.Clone();
        root.EnumerateObject().Select(p => p.Name).Should().Equal(EnvelopeKeys);
        root.GetProperty("success").GetBoolean().Should().BeFalse();
        root.GetProperty("result").ValueKind.Should().Be(JsonValueKind.Null);
        return root;
    }

    private static string CodeOf(JsonElement envelope) =>
        envelope.GetProperty("errors").EnumerateArray().Should().ContainSingle().Subject.GetProperty("code").GetString()!;

    // ── 1. A result is the body ─────────────────────────────────────────────────

    [Fact]
    public async Task A_query_answers_200_with_the_result_itself()
    {
        var id = Guid.Parse("4b8f6a35-3a8c-4f7e-9d1e-1f0e3c2b7a10");
        var dispatcher = Dispatcher();
        dispatcher.QueryAsync<ShelfDto>(Arg.Any<IQuery<ShelfDto>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<ShelfDto>.Success(new ShelfDto(id, "Top")));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().GetAsync($"/shelves/{id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be($$"""{"id":"{{id}}","name":"Top"}""");
    }

    [Fact]
    public async Task A_command_with_a_value_answers_200_with_the_value_itself()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync<string>(Arg.Any<App.ICommand<string>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<string>.Success("pong"));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/ping", Json("""{"name":"x"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("\"pong\"");
    }

    // ── 2. No value, no body ────────────────────────────────────────────────────

    [Fact]
    public async Task A_command_without_a_value_answers_204_without_a_body()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync($"/shelves/{Guid.NewGuid()}/close", Json("""{"reason":"full"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    // ── 3. The refusal keeps its form, byte for byte ────────────────────────────

    [Fact]
    public async Task A_refusal_is_the_same_envelope_byte_for_byte()
    {
        var dispatcher = Dispatcher();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>())
            .Returns(AppResult.Failure(EnrichedError.From(new CancellationWindowClosed(new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.Zero)))));
        using var host = await StartAsync(dispatcher);
        var request = new HttpRequestMessage(HttpMethod.Post, $"/shelves/{Guid.NewGuid()}/close") { Content = Json("""{"reason":"late"}""") };
        request.Headers.Add("X-Correlation-ID", "trace-42");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Be(
            """{"success":false,"result":null,"errors":[{"code":"shop.order.cancellation-window-closed","message":"It is too late to cancel this order.","field":null,"details":{"closedAt":"2026-11-29T12:30:00+00:00"}}],"correlationId":"trace-42","timestamp":"2026-11-29T12:31:00+00:00"}""");
    }

    // ── 4. Binding, validator, exception: the same envelope ────────────────────

    [Fact]
    public async Task A_binding_failure_is_the_envelope()
    {
        using var host = await StartAsync(Dispatcher());

        var response = await host.GetTestClient().PostAsync($"/shelves/{Guid.NewGuid()}/close", Json("{}"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.value.is-required");
    }

    [Fact]
    public async Task A_validator_failure_is_the_envelope()
    {
        using var host = await StartAsync(Dispatcher());

        var response = await host.GetTestClient().PostAsync($"/shelves/{Guid.NewGuid()}/close", Json("""{"reason":"far too long a reason"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        CodeOf(await EnvelopeOf(response)).Should().Be("validation.maximum-length.failed");
    }

    [Fact]
    public async Task An_unhandled_exception_is_the_envelope()
    {
        var dispatcher = Dispatcher();
        dispatcher.QueryAsync<ShelfDto>(Arg.Any<IQuery<ShelfDto>>(), Arg.Any<CancellationToken>())
            .Returns<AppResult<ShelfDto>>(_ => throw new InvalidOperationException("boom"));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().GetAsync($"/shelves/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.server.internal-error");
    }

    // ── 5. Answers the endpoint did not write ───────────────────────────────────

    [Fact]
    public async Task A_request_without_credentials_is_the_envelope_with_401()
    {
        using var host = await StartAsync(Dispatcher());

        var response = await host.GetTestClient().GetAsync("/secret");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.request.unauthorized");
    }

    [Fact]
    public async Task A_request_without_the_right_is_the_envelope_with_403()
    {
        using var host = await StartAsync(Dispatcher());
        var request = new HttpRequestMessage(HttpMethod.Get, "/secret");
        request.Headers.Add("X-User", "alice");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.request.forbidden");
    }

    [Fact]
    public async Task An_unknown_route_is_the_envelope_with_404()
    {
        using var host = await StartAsync(Dispatcher());
        var request = new HttpRequestMessage(HttpMethod.Get, "/nowhere");
        request.Headers.Add("X-Correlation-ID", "trace-7");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var envelope = await EnvelopeOf(response);
        CodeOf(envelope).Should().Be("general.route.not-found");
        envelope.GetProperty("correlationId").GetString().Should().Be("trace-7");
        envelope.GetProperty("timestamp").GetDateTimeOffset().Should().Be(Now);
    }

    [Fact]
    public async Task A_wrong_method_is_the_envelope_with_405()
    {
        using var host = await StartAsync(Dispatcher());

        var response = await host.GetTestClient().GetAsync("/ping");

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.method.not-allowed");
    }

    [Fact]
    public async Task A_wrong_content_type_is_the_envelope_with_415()
    {
        using var host = await StartAsync(Dispatcher());

        var response = await host.GetTestClient().PostAsync("/ping", new StringContent("name=x", Encoding.UTF8, "text/plain"));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.media-type.unsupported");
    }

    [Fact]
    public async Task Too_many_requests_is_the_envelope_with_429()
    {
        var dispatcher = Dispatcher();
        dispatcher.QueryAsync<string>(Arg.Any<IQuery<string>>(), Arg.Any<CancellationToken>()).Returns(AppResult<string>.Success("ok"));
        using var host = await StartAsync(dispatcher);
        var client = host.GetTestClient();

        (await client.GetAsync("/limited")).StatusCode.Should().Be(HttpStatusCode.OK);
        var response = await client.GetAsync("/limited");

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        CodeOf(await EnvelopeOf(response)).Should().Be("general.request.rate-limited");
    }

    [Fact]
    public async Task A_head_request_and_a_304_get_no_body()
    {
        using var host = await StartAsync(Dispatcher());
        var client = host.GetTestClient();

        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/nowhere"));
        var notModified = await client.GetAsync("/not-modified");

        head.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await head.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await notModified.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    // ── 6. A success does not change from request to request ───────────────────

    [Fact]
    public async Task Two_identical_gets_answer_the_same_bytes()
    {
        var id = Guid.NewGuid();
        var dispatcher = Dispatcher();
        dispatcher.QueryAsync<ShelfDto>(Arg.Any<IQuery<ShelfDto>>(), Arg.Any<CancellationToken>())
            .Returns(_ => AppResult<ShelfDto>.Success(new ShelfDto(id, "Top")));
        using var host = await StartAsync(dispatcher);
        var client = host.GetTestClient();

        var first = await client.GetByteArrayAsync($"/shelves/{id}");
        var second = await client.GetByteArrayAsync($"/shelves/{id}");

        second.Should().Equal(first);
    }

    // ── 8. What the endpoint declares ──────────────────────────────────────────

    [Fact]
    public async Task The_endpoint_declares_the_result_on_success_and_the_envelope_on_failure()
    {
        using var host = await StartAsync(Dispatcher());
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();

        IProducesResponseTypeMetadata[] Declared(string route) => endpoints
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == route)
            .Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().ToArray();

        var query = Declared("shelves/{id}");
        query.Should().Contain(p => p.StatusCode == 200 && p.Type == typeof(ShelfDto));
        query.Where(p => p.StatusCode >= 400).Should().NotBeEmpty()
            .And.OnlyContain(p => p.Type == typeof(Envelope<object?>));
        query.Should().NotContain(p => p.Type == typeof(Envelope<ShelfDto>));

        var command = Declared("shelves/{id}/close");
        command.Should().Contain(p => p.StatusCode == 204);
        command.Should().NotContain(p => p.StatusCode == 200);
        command.Where(p => p.StatusCode >= 400).Should().NotBeEmpty()
            .And.OnlyContain(p => p.Type == typeof(Envelope<object?>));
    }
}
