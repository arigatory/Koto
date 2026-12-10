using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Api.AspNetCore.Tests;

public sealed record ShelfDto(string Name);

[ApiController]
[Route("mvc/shelves")]
public sealed class ShelvesController : ControllerBase
{
    [HttpGet("{id:int}")]
    public ActionResult<ShelfDto> Get(int id) =>
        (id == 1 ? AppResult<ShelfDto>.Success(new ShelfDto("Top")) : AppResult<ShelfDto>.Failure(EnrichedError.From(new TestError("shop.shelf.not-found", "No such shelf."))))
            .ToActionResult(this);

    [HttpPost("{id:int}/close")]
    public IActionResult Close(int id) => AppResult.Ok.ToActionResult(this);
}

/// <summary>
/// ADR-041 for Minimal APIs and MVC: a success is the result itself (204 without a value); every failure, the ones no
/// endpoint wrote included, is the envelope — <c>UseKotoExceptionHandler()</c> puts both in the pipeline.
/// </summary>
public class HttpAnswersTests
{
    private static async Task<IHost> StartAsync() =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixedTimeProvider.Default));
                    services.AddRouting();
                    services.AddKotoAspNetCore();
                    services.AddControllers().AddApplicationPart(typeof(HttpAnswersTests).Assembly);
                })
                .Configure(app =>
                {
                    app.UseKotoExceptionHandler();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/minimal/shelves/{id:int}", (int id, HttpContext http) =>
                            AppResult<ShelfDto>.Success(new ShelfDto("Top")).ToHttpResult(http));
                        endpoints.MapPost("/minimal/shelves/{id:int}/close", (int id, HttpContext http) => AppResult.Ok.ToHttpResult(http));
                        endpoints.MapPost("/minimal/rename", (RenameThing command) => Results.Ok(command.Name));
                        endpoints.MapControllers();
                    });
                }))
            .StartAsync();

    private static async Task<string> CodeOf(HttpResponseMessage response)
    {
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("success", "result", "errors", "correlationId", "timestamp");
        root.GetProperty("success").GetBoolean().Should().BeFalse();
        return root.GetProperty("errors").EnumerateArray().Should().ContainSingle().Subject.GetProperty("code").GetString()!;
    }

    [Theory]
    [InlineData("/minimal/shelves/1")]
    [InlineData("/mvc/shelves/1")]
    public async Task A_result_is_the_body(string uri)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(uri);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"name":"Top"}""");
    }

    [Theory]
    [InlineData("/minimal/shelves/1/close")]
    [InlineData("/mvc/shelves/1/close")]
    public async Task No_value_is_204_without_a_body(string uri)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(uri, content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_refusal_is_the_envelope()
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync("/mvc/shelves/2");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CodeOf(response)).Should().Be("shop.shelf.not-found");
    }

    [Theory]
    [InlineData("GET", "/nowhere", HttpStatusCode.NotFound, "general.route.not-found")]
    [InlineData("GET", "/minimal/rename", HttpStatusCode.MethodNotAllowed, "general.method.not-allowed")]
    [InlineData("POST", "/minimal/rename", HttpStatusCode.UnsupportedMediaType, "general.media-type.unsupported")]
    public async Task An_answer_no_endpoint_wrote_is_the_envelope(string method, string uri, HttpStatusCode status, string code)
    {
        using var host = await StartAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (method == "POST")
            request.Content = new StringContent("name", Encoding.UTF8, "text/plain");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(status);
        (await CodeOf(response)).Should().Be(code);
    }
}
