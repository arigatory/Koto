using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using FastEndpoints;
using Koto.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Tests.IdentityForm;

/// <summary>
/// The form check of owner's decision A1: the six endpoints with attempt limits of the Identity plan (Task 16) on Koto's
/// endpoints — limits before the command, settling by the outcome of the password check after it, the hashing queue for
/// the whole request, places given back when the command throws — and the answers the plan's Tasks 14–16 expect.
/// </summary>
public class IdentityFormTests
{
    private const string Ann = "ann@x.io";

    private readonly AttemptGuard _guard = new();
    private readonly PasswordHashingGate _gate = new(places: 1);
    private readonly ICqrsDispatcher _dispatcher = Substitute.For<ICqrsDispatcher>();

    private static readonly TokenPair Pair = new("access", FixedTimeProvider.Default, "refresh", FixedTimeProvider.Default);

    private async Task<IHost> StartAsync() =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixedTimeProvider.Default));
                    services.AddSingleton(_guard);
                    services.AddSingleton(_gate);
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddKotoApi();
                    services.AddFastEndpoints(o => o.Assemblies = [typeof(IdentityFormTests).Assembly]);
                    services.AddScoped(_ => _dispatcher);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    // The access token of the real service: here the caller comes in headers.
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers["X-Sub"].FirstOrDefault() is { } sub)
                        {
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                                [new Claim("sub", sub), new Claim("sid", Guid.NewGuid().ToString()), new Claim("gen", "1"), new Claim("email", Ann)],
                                "token"));
                        }

                        return next(context);
                    });
                    app.UseRouting();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints());
                }))
            .StartAsync();

    private static async Task<HttpResponseMessage> PostAsync(IHost host, string path, string json, string ip = "10.0.0.1", bool signedIn = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Forwarded-For", ip);
        if (signedIn) request.Headers.Add("X-Sub", Guid.NewGuid().ToString());
        return await host.GetTestClient().SendAsync(request);
    }

    private static async Task<string> CodeOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!;

    // The response is disposed right after the client has it: what it gives back comes a moment later.
    private static async Task SettledAsync(Func<bool> done)
    {
        for (var tries = 0; tries < 100 && !done(); tries++)
            await Task.Delay(10);
        done().Should().BeTrue();
    }

    private void SignInAnswers(AppResult<TokenPair> answer) =>
        _dispatcher.SendAsync<TokenPair>(Arg.Any<App.ICommand<TokenPair>>(), Arg.Any<CancellationToken>()).Returns(answer);

    private static AppResult<TokenPair> Refused(Koto.Domain.Error error) => AppResult<TokenPair>.Failure(EnrichedError.From(error));

    private const string PairKey = $"signin-fail:{Ann}:10.0.0.1";
    private const string AddressKey = $"signin-fail:{Ann}";

    // ── login ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_sixth_attempt_after_five_wrong_passwords_is_429_even_with_the_right_password()
    {
        SignInAnswers(Refused(new CredentialsAreWrong()));
        using var host = await StartAsync();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var wrong = await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"wrong"}""");
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await SettledAsync(() => _gate.Inside == 0);
        }

        SignInAnswers(AppResult<TokenPair>.Success(Pair));
        var sixth = await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"right"}""");

        sixth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await CodeOf(sixth)).Should().Be("identity.attempts.rate-limited");
        sixth.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(AttemptGuard.RetryAfterSeconds));
        await _dispatcher.ReceivedWithAnyArgs(5).SendAsync<TokenPair>(default!, default);
    }

    [Fact]
    public async Task A_successful_sign_in_forgets_the_failures_of_the_pair()
    {
        SignInAnswers(Refused(new CredentialsAreWrong()));
        using var host = await StartAsync();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"wrong"}""");
            await SettledAsync(() => _gate.Inside == 0);
        }
        _guard.Taken(PairKey).Should().Be(4);

        SignInAnswers(AppResult<TokenPair>.Success(Pair));
        var right = await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"right"}""");

        right.StatusCode.Should().Be(HttpStatusCode.OK);
        (await right.Content.ReadAsStringAsync()).Should().Contain("\"accessToken\":\"access\"").And.NotContain("success");
        _guard.Taken(PairKey).Should().Be(0);
        _guard.Taken(AddressKey).Should().Be(4, "a right password gives back its own place at the address, not the failures");
    }

    [Fact]
    public async Task An_unconfirmed_address_counts_as_a_right_password()
    {
        SignInAnswers(Refused(new EmailIsNotConfirmed()));
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"right"}""");

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        _guard.Taken(PairKey).Should().Be(0);
    }

    [Fact]
    public async Task A_sign_in_whose_command_throws_gives_both_places_back()
    {
        _dispatcher.SendAsync<TokenPair>(Arg.Any<App.ICommand<TokenPair>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("the database is gone"));
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"right"}""");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        await SettledAsync(() => _guard.Taken(PairKey) == 0 && _guard.Taken(AddressKey) == 0 && _gate.Inside == 0);
    }

    [Fact]
    public async Task A_full_hashing_queue_answers_429_and_does_not_count_as_a_failed_sign_in()
    {
        using var occupied = await _gate.EnterAsync(CancellationToken.None);
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/login", $$"""{"email":"{{Ann}}","password":"right"}""");

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter.Should().NotBeNull();
        await _dispatcher.DidNotReceiveWithAnyArgs().SendAsync<TokenPair>(default!, default);
        await SettledAsync(() => _guard.Taken(PairKey) == 0 && _guard.Taken(AddressKey) == 0);
    }

    // ── change-password ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_wrong_current_password_counts_as_a_failed_sign_in_and_the_caller_comes_from_the_token()
    {
        _dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>())
            .Returns(AppResult.Failure(EnrichedError.From(new CurrentPasswordIsWrong()).ForField("currentPassword")));
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/change-password", """{"currentPassword":"wrong","newPassword":"new-password"}""", signedIn: true);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await CodeOf(response)).Should().Be("identity.current-password.wrong");
        _guard.Taken(PairKey).Should().Be(1);
        await _dispatcher.Received(1).SendAsync(
            Arg.Is<App.ICommand>(c => c is ChangePasswordCommand && ((ChangePasswordCommand)c).Caller.Generation == 1), Arg.Any<CancellationToken>());
        await SettledAsync(() => _gate.Inside == 0);
    }

    [Fact]
    public async Task A_changed_password_gives_the_places_back_and_answers_204()
    {
        _dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/change-password", """{"currentPassword":"right","newPassword":"new-password"}""", signedIn: true);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _guard.Taken(PairKey).Should().Be(0);
        _guard.Taken(AddressKey).Should().Be(0);
    }

    // ── register, resend-confirmation, forgot-password, reset-password ──────────

    [Theory]
    [InlineData("/auth/register", """{"email":"ann@x.io","password":"password-1"}""")]
    [InlineData("/auth/resend-confirmation", """{"email":"ann@x.io"}""")]
    [InlineData("/auth/forgot-password", """{"email":"ann@x.io"}""")]
    public async Task The_eleventh_request_from_one_address_in_an_hour_is_429(string path, string json)
    {
        _dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync();
        for (var request = 0; request < AttemptGuard.IpLimit; request++)
        {
            var accepted = await PostAsync(host, path, json);
            accepted.StatusCode.Should().Be(HttpStatusCode.NoContent);
            await SettledAsync(() => _gate.Inside == 0);
        }

        var eleventh = await PostAsync(host, path, json);
        var another = await PostAsync(host, path, json, ip: "10.0.0.2");

        eleventh.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        eleventh.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(AttemptGuard.RetryAfterSeconds));
        another.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await _dispatcher.ReceivedWithAnyArgs(AttemptGuard.IpLimit + 1).SendAsync(default(App.ICommand)!, default);
    }

    [Theory]
    [InlineData("/auth/register", """{"email":"ann@x.io","password":"password-1"}""")]
    [InlineData("/auth/reset-password", """{"token":"t","newPassword":"password-1"}""")]
    public async Task A_method_that_hashes_waits_for_a_place_in_the_queue_for_the_whole_request(string path, string json)
    {
        _dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync();
        using (await _gate.EnterAsync(CancellationToken.None))
        {
            var full = await PostAsync(host, path, json);
            full.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        var free = await PostAsync(host, path, json);

        free.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await SettledAsync(() => _gate.Inside == 0);
        await _dispatcher.ReceivedWithAnyArgs(1).SendAsync(default(App.ICommand)!, default);
    }

    // ── refresh ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Reusing_an_old_refresh_token_commits_the_end_of_the_session_and_answers_401()
    {
        _dispatcher.SendAsync<RefreshOutcome>(Arg.Any<App.ICommand<RefreshOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<RefreshOutcome>.Success(new RefreshOutcome.ReuseDetected()));
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/refresh", """{"refreshToken":"old"}""");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await CodeOf(response)).Should().Be("identity.refresh-token-reuse.unauthorized");
    }

    [Fact]
    public async Task Refreshing_answers_the_new_pair_without_an_envelope()
    {
        _dispatcher.SendAsync<RefreshOutcome>(Arg.Any<App.ICommand<RefreshOutcome>>(), Arg.Any<CancellationToken>())
            .Returns(AppResult<RefreshOutcome>.Success(new RefreshOutcome.Refreshed(Pair)));
        using var host = await StartAsync();

        var response = await PostAsync(host, "/auth/refresh", """{"refreshToken":"current"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"refreshToken\":\"refresh\"").And.NotContain("success");
    }
}
