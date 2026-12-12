using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Koto.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Api.AspNetCore.Tests;

public enum ThingState { New, Done }

/// <summary>A query read from the query string.</summary>
public sealed record FindThings(string Status, int Page, string? Note = null, int PageSize = 20);

[ApiController]
public sealed class FindThingsController : ControllerBase
{
    [HttpGet("/mvc/things")]
    public IActionResult Find([FromQuery] string status, [FromQuery] int page, [FromQuery] string? note, [FromQuery] int pageSize = 20) =>
        Ok($"{status}:{page}:{note}:{pageSize}");

    [HttpGet("/mvc/things2")]
    public IActionResult FindAsRecord([FromQuery] FindThings query) => Ok($"{query.Status}:{query.Page}");

    [HttpGet("/mvc/things/{id:guid}")]
    public IActionResult One(Guid id, [FromQuery] ThingState state, [FromHeader(Name = "X-Tenant")] string tenant) => Ok($"{id}:{state}:{tenant}");
}

/// <summary>
/// Strict binding of a request without a body (ADR-041, decision 3b of round 4): a non-nullable value the route, the
/// query string or a header leaves out is <c>general.value.is-required</c> bound to its field, as in a body and as in
/// FastEndpoints; a value that is there but not of its type is <c>general.request.malformed</c> bound to its field. The
/// answer is read from the endpoint's parameters (Minimal APIs) and from the model state (MVC), never from the text of
/// an exception.
/// </summary>
public class StrictQueryBindingTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<IHost> StartAsync() =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoAspNetCore();
                    services.AddControllers().AddApplicationPart(typeof(StrictQueryBindingTests).Assembly);
                })
                .Configure(app =>
                {
                    app.UseKotoErrorResponses();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/minimal/things", (string status, int page, string? note, int pageSize = 20) =>
                            $"{status}:{page}:{note}:{pageSize}");
                        endpoints.MapGet("/minimal/things2", ([AsParameters] FindThings query) => $"{query.Status}:{query.Page}");
                        endpoints.MapGet("/minimal/things/{id:guid}", (Guid id, ThingState state, [FromHeader(Name = "X-Tenant")] string tenant) =>
                            $"{id}:{state}:{tenant}");
                        endpoints.MapControllers();
                    });
                }))
            .StartAsync();

    [Theory]
    [InlineData("/minimal/things?page=2")]
    [InlineData("/minimal/things2?page=2")]
    [InlineData("/mvc/things?page=2")]
    [InlineData("/mvc/things2?page=2")]
    public async Task A_missing_query_value_is_required_with_its_field(string uri)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(uri);

        (await ErrorsOf(response)).Should().Equal(("general.value.is-required", "status"));
    }

    [Theory]
    [InlineData("/minimal/things")]
    [InlineData("/minimal/things2")]
    [InlineData("/mvc/things")]
    [InlineData("/mvc/things2")]
    public async Task Every_missing_value_is_named_a_value_type_included(string uri)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(uri);

        (await ErrorsOf(response)).Should().BeEquivalentTo(
            [("general.value.is-required", "status"), ("general.value.is-required", "page")]);
    }

    [Theory]
    [InlineData("/minimal/things?status=new&page=x")]
    [InlineData("/minimal/things2?status=new&page=x")]
    [InlineData("/mvc/things?status=new&page=x")]
    [InlineData("/mvc/things2?status=new&page=x")]
    public async Task A_value_of_the_wrong_type_is_malformed_with_its_field(string uri)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(uri);

        (await ErrorsOf(response)).Should().Equal(("general.request.malformed", "page"));
    }

    [Theory]
    [InlineData("/minimal/things?status=new&page=2", "new:2::20")]
    [InlineData("/minimal/things2?status=new&page=2", "new:2")]
    [InlineData("/mvc/things?status=new&page=2", "new:2::20")]
    [InlineData("/mvc/things2?status=new&page=2", "new:2")]
    public async Task A_nullable_value_and_a_value_with_a_default_stay_optional(string uri, string answer)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(uri);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain(answer);
    }

    [Theory]
    [InlineData("/minimal/things/")]
    [InlineData("/mvc/things/")]
    public async Task A_header_and_an_enum_follow_the_same_rule(string prefix)
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var uri = prefix + Guid.NewGuid();

        var noHeader = await client.GetAsync(uri + "?state=Done");
        var wrongEnum = new HttpRequestMessage(HttpMethod.Get, uri + "?state=Lost");
        wrongEnum.Headers.Add("X-Tenant", "t1");
        var complete = new HttpRequestMessage(HttpMethod.Get, uri + "?state=Done");
        complete.Headers.Add("X-Tenant", "t1");

        // The envelope writes every field in camelCase, a header's name included.
        (await ErrorsOf(noHeader)).Should().Equal(("general.value.is-required", "x-Tenant"));
        (await ErrorsOf(await client.SendAsync(wrongEnum))).Should().Equal(("general.request.malformed", "state"));
        (await client.SendAsync(complete)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<IReadOnlyList<(string Code, string? Field)>> ErrorsOf(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var envelope = JsonSerializer.Deserialize<Envelope<object?>>(body, Web);
        envelope!.Success.Should().BeFalse();
        return envelope.Errors.Select(e => (e.Code, e.Field)).ToArray();
    }
}
