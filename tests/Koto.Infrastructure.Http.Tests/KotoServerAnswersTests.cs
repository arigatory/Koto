using System.Net;
using AwesomeAssertions;
using Koto.Api.AspNetCore;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Infrastructure.Http.Tests;

public sealed record ForecastDto(string City, double Temperature);

public sealed record ForecastNotFound(string City) : Error("weather.forecast.not-found", "No forecast for this city.");

/// <summary>A typed client of another Koto service, as an application writes it.</summary>
public sealed class ForecastClient(HttpClient http) : ServiceHttpClient(http)
{
    public Task<Result<ForecastDto>> ForecastAsync(string city, CancellationToken ct) =>
        ReadResultAsync<ForecastDto>(Http.GetAsync($"/forecasts/{city}", ct), ct);

    public Task<Result> RefreshAsync(string city, CancellationToken ct) =>
        ReadResultAsync(Http.PostAsync($"/forecasts/{city}/refresh", content: null, ct), ct);

    public Task<Result<ForecastDto>> ReadAsync(string uri, CancellationToken ct) =>
        ReadResultAsync<ForecastDto>(Http.GetAsync(uri, ct), ct);
}

/// <summary>
/// ADR-041, section 6, item 7: <see cref="ServiceHttpClient"/> reads what a Koto service answers since ADR-041 — the
/// result itself, 204 without a body, the envelope of a refusal (also one no endpoint wrote) — and a body that is not
/// an envelope becomes an error by its status.
/// </summary>
public sealed class KotoServerAnswersTests
{
    private static async Task<IHost> StartAsync() =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoAspNetCore();
                })
                .Configure(app =>
                {
                    app.UseKotoErrorResponses();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/forecasts/{city}", (string city, HttpContext http) =>
                            (city == "london"
                                ? AppResult<ForecastDto>.Success(new ForecastDto("London", 22.5))
                                : AppResult<ForecastDto>.Failure(EnrichedError.From(new ForecastNotFound(city)))).ToHttpResult(http));
                        endpoints.MapPost("/forecasts/{city}/refresh", (string city, HttpContext http) => AppResult.Ok.ToHttpResult(http));
                        endpoints.MapGet("/crash", string () => throw new InvalidOperationException("boom"));
                        endpoints.MapGet("/gateway", () => Results.Content("<html>Bad gateway</html>", "text/html", statusCode: 502));
                    });
                }))
            .StartAsync();

    private static ForecastClient ClientOf(IHost host) => new(host.GetTestClient());

    [Fact]
    public async Task A_result_without_the_envelope_is_read()
    {
        using var host = await StartAsync();

        var result = await ClientOf(host).ForecastAsync("london", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(new ForecastDto("London", 22.5));
    }

    [Fact]
    public async Task A_204_without_a_body_is_ok()
    {
        using var host = await StartAsync();

        var result = await ClientOf(host).RefreshAsync("london", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task The_envelope_of_a_refusal_keeps_its_code_and_details()
    {
        using var host = await StartAsync();

        var result = await ClientOf(host).ForecastAsync("paris", CancellationToken.None);

        var error = result.FirstError.Should().BeOfType<RemoteError>().Subject;
        error.Code.Should().Be("weather.forecast.not-found");
        error.Details.Should().ContainKey("city");
    }

    // Owner decision 5 (2026-12-11): a refusal no endpoint of the other service wrote — its authentication, routing, rate
    // limiter, exception handler — says something about this service's call, not about this service's client. It goes
    // through MapErrorResponse by its status, as a body-less answer did before ADR-041, and is never passed on as is.
    [Fact]
    public async Task The_envelope_of_a_refusal_no_endpoint_wrote_is_an_error_by_its_status()
    {
        using var host = await StartAsync();

        var route = await ClientOf(host).ReadAsync("/nowhere", CancellationToken.None);
        var method = await ClientOf(host).ReadAsync("/forecasts/london/refresh", CancellationToken.None);
        var crash = await ClientOf(host).ReadAsync("/crash", CancellationToken.None);

        route.FirstError.Should().BeOfType<HttpErrors.ResourceNotFound>();
        method.FirstError.Should().BeOfType<HttpErrors.UpstreamFailed>().Which.StatusCode.Should().Be(405);
        crash.FirstError.Should().BeOfType<HttpErrors.UpstreamFailed>().Which.StatusCode.Should().Be(500);
    }

    // Every error Koto.Api.AspNetCore writes for an answer no endpoint wrote, found by reflection: a new one cannot be
    // forgotten here. RequestIsMalformed is written by binding, for a request the endpoint read.
    [Fact]
    public void The_codes_read_by_status_are_the_codes_Koto_writes_for_answers_no_endpoint_wrote()
    {
        var written = typeof(ServerError).Assembly.GetExportedTypes()
            .Where(type => typeof(Error).IsAssignableFrom(type) && !type.IsAbstract && type != typeof(RequestIsMalformed))
            .Select(type =>
            {
                var constructor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
                var arguments = constructor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null);
                return ((Error)constructor.Invoke([.. arguments])).Code;
            })
            .ToArray();

        written.Should().Contain(["general.server.internal-error", "general.server.unavailable"]);
        ServiceHttpClient.CodesReadByStatus.Should().BeEquivalentTo(written);
    }

    [Fact]
    public async Task A_refusal_that_is_not_an_envelope_is_an_error_by_its_status()
    {
        using var host = await StartAsync();

        var result = await ClientOf(host).ReadAsync("/gateway", CancellationToken.None);

        result.FirstError.Should().BeOfType<HttpErrors.UpstreamFailed>().Which.StatusCode.Should().Be((int)HttpStatusCode.BadGateway);
    }
}
