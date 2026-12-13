using System.Net;
using System.Net.Http.Headers;
using System.Text;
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

public sealed record BoardDto(string Title);

/// <summary>A result that cannot be written: its serialization throws half way.</summary>
public sealed record BrokenBoardDto(string Title)
{
    public string Owner => throw new InvalidOperationException("The owner cannot be read.");
}

/// <summary>The board of the tests: number 1 exists, with the title the test gave.</summary>
public sealed class Boards
{
    public string Title { get; set; } = "Chores";

    public AppResult<BoardDto> Find(int id) =>
        id == 1
            ? AppResult<BoardDto>.Success(new BoardDto(Title))
            : AppResult<BoardDto>.Failure(EnrichedError.From(new TestError("boards.board.not-found", "No such board.")));
}

[ApiController]
[Route("mvc/boards")]
public sealed class BoardsController(Boards boards) : ControllerBase
{
    [HttpGet("{id:int}")]
    public ActionResult<BoardDto> Get(int id) => boards.Find(id).ToActionResult(this);

    [HttpGet("live/{id:int}")]
    [NoConditionalGet]
    public ActionResult<BoardDto> Live(int id) => boards.Find(id).ToActionResult(this);

    [HttpPost("find/{id:int}")]
    public ActionResult<BoardDto> Find(int id) => boards.Find(id).ToActionResult(this);

    [HttpGet("public/{id:int}")]
    public ActionResult<BoardDto> Public(int id)
    {
        Response.Headers.CacheControl = "public, max-age=60";
        return boards.Find(id).ToActionResult(this);
    }

    [HttpGet("broken/{id:int}")]
    public ActionResult<BrokenBoardDto> Broken(int id) =>
        AppResult<BrokenBoardDto>.Success(new BrokenBoardDto(boards.Title)).ToActionResult(this);
}

/// <summary>
/// ADR-046 for Minimal APIs and MVC: a success with a body that <c>ToHttpResult</c> or <c>ToActionResult</c> answers to
/// a GET carries an <c>ETag</c> and <c>Cache-Control: private, no-cache</c>, and a request whose <c>If-None-Match</c>
/// names the tag gets 304 without a body.
/// </summary>
public class ConditionalGetTests
{
    private const string Body = """{"title":"Chores"}""";

    // The client reads the header into its parts; on the wire it is "private, no-cache".
    private static readonly CacheControlHeaderValue PrivateAndChecked = new() { Private = true, NoCache = true };

    private static async Task<IHost> StartAsync(
        Action<KotoApiOptions>? configure = null, bool errorResponses = true, Boards? boards = null) =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixedTimeProvider.Default));
                    services.AddSingleton(boards ?? new Boards());
                    services.AddRouting();
                    services.AddKotoAspNetCore(configure);
                    services.AddControllers().AddApplicationPart(typeof(ConditionalGetTests).Assembly);
                })
                .Configure(app =>
                {
                    if (errorResponses)
                        app.UseKotoErrorResponses();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/minimal/boards/{id:int}", (int id, Boards found, HttpContext http) => found.Find(id).ToHttpResult(http));
                        endpoints.MapGet("/minimal/boards/live/{id:int}", (int id, Boards found, HttpContext http) => found.Find(id).ToHttpResult(http))
                            .WithMetadata(new NoConditionalGetAttribute());
                        endpoints.MapPost("/minimal/boards/find/{id:int}", (int id, Boards found, HttpContext http) => found.Find(id).ToHttpResult(http));
                        endpoints.MapGet("/minimal/boards/public/{id:int}", (int id, Boards found, HttpContext http) =>
                        {
                            http.Response.Headers.CacheControl = "public, max-age=60";
                            return found.Find(id).ToHttpResult(http);
                        });
                        endpoints.MapGet("/minimal/boards/broken/{id:int}", (int id, Boards found, HttpContext http) =>
                            AppResult<BrokenBoardDto>.Success(new BrokenBoardDto(found.Title)).ToHttpResult(http));
                        endpoints.MapControllers();
                    });
                }))
            .StartAsync();

    private static Task<HttpResponseMessage> Send(IHost host, HttpMethod method, string uri, string? ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(method, uri);
        if (ifNoneMatch is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return host.GetTestClient().SendAsync(request);
    }

    private static Task<HttpResponseMessage> Get(IHost host, string uri, string? ifNoneMatch = null) =>
        Send(host, HttpMethod.Get, uri, ifNoneMatch);

    [Theory]
    [InlineData("/minimal/boards/1")]
    [InlineData("/mvc/boards/1")]
    public async Task A_get_answers_the_result_with_an_ETag_and_asks_the_client_to_check_before_reuse(string uri)
    {
        using var host = await StartAsync();

        var response = await Get(host, uri);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentLength.Should().Be(Encoding.UTF8.GetByteCount(Body));
        response.Headers.ETag!.IsWeak.Should().BeTrue();
        response.Headers.CacheControl.Should().Be(PrivateAndChecked);
    }

    [Fact]
    public async Task The_tag_names_the_body_whichever_way_it_was_answered()
    {
        using var host = await StartAsync();

        var minimal = (await Get(host, "/minimal/boards/1")).Headers.ETag;
        var mvc = (await Get(host, "/mvc/boards/1")).Headers.ETag;

        mvc.Should().Be(minimal);
    }

    [Theory]
    [InlineData("/minimal/boards/1")]
    [InlineData("/mvc/boards/1")]
    public async Task A_request_that_names_the_tag_gets_304_without_a_body(string uri)
    {
        using var host = await StartAsync();
        var tag = (await Get(host, uri)).Headers.ETag!;

        var response = await Get(host, uri, ifNoneMatch: tag.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        response.Content.Headers.ContentType.Should().BeNull();
        response.Headers.ETag.Should().Be(tag);
        response.Headers.CacheControl.Should().Be(PrivateAndChecked);
    }

    [Theory]
    [InlineData("/minimal/boards/1")]
    [InlineData("/mvc/boards/1")]
    public async Task A_request_that_names_a_stale_tag_gets_the_new_body_and_the_new_tag(string uri)
    {
        var boards = new Boards();
        using var host = await StartAsync(boards: boards);
        var stale = (await Get(host, uri)).Headers.ETag!;
        boards.Title = "Errands";

        var response = await Get(host, uri, ifNoneMatch: stale.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"title":"Errands"}""");
        response.Headers.ETag.Should().NotBe(stale);
    }

    [Theory]
    [InlineData("/minimal/boards/2")]
    [InlineData("/mvc/boards/2")]
    public async Task A_refusal_carries_no_tag_and_is_never_304(string uri)
    {
        using var host = await StartAsync();

        var response = await Get(host, uri, ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("boards.board.not-found");
        response.Headers.ETag.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
    }

    [Theory]
    [InlineData("POST", "/minimal/boards/find/1")]
    [InlineData("POST", "/mvc/boards/find/1")]
    [InlineData("GET", "/minimal/boards/live/1")]
    [InlineData("GET", "/mvc/boards/live/1")]
    public async Task Another_method_and_an_endpoint_marked_NoConditionalGet_answer_as_before(string method, string uri)
    {
        using var host = await StartAsync();

        var response = await Send(host, new HttpMethod(method), uri, ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Headers.ETag.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
    }

    [Theory]
    [InlineData("/minimal/boards/1")]
    [InlineData("/mvc/boards/1")]
    public async Task A_service_that_turned_it_off_answers_as_before(string uri)
    {
        using var host = await StartAsync(configure: options => options.ConditionalGet = false);

        var response = await Get(host, uri, ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Headers.ETag.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
    }

    [Theory]
    [InlineData("/minimal/boards/1")]
    [InlineData("/mvc/boards/1")]
    public async Task It_needs_nothing_in_the_pipeline(string uri)
    {
        using var host = await StartAsync(errorResponses: false);

        var response = await Get(host, uri, ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Theory]
    [InlineData("/minimal/boards/public/1")]
    [InlineData("/mvc/boards/public/1")]
    public async Task A_cache_control_the_endpoint_set_itself_stays(string uri)
    {
        using var host = await StartAsync();

        var response = await Get(host, uri);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag.Should().NotBeNull();
        response.Headers.CacheControl.Should().Be(new CacheControlHeaderValue { Public = true, MaxAge = TimeSpan.FromSeconds(60) });
    }

    [Theory]
    [InlineData("/minimal/boards/broken/1")]
    [InlineData("/mvc/boards/broken/1")]
    public async Task A_body_that_breaks_while_it_is_written_is_answered_by_the_envelope_and_nothing_of_it_is_sent(string uri)
    {
        using var host = await StartAsync();

        var response = await Get(host, uri, ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().StartWith("{\"success\":false").And.Contain("general.server.internal-error");
        response.Headers.ETag.Should().BeNull();
    }

    // ── Outside a routed request the results are the plain ones ────────────────

    private sealed class TestController : ControllerBase;

    [Fact]
    public void A_unit_test_over_a_bare_context_still_gets_the_plain_results()
    {
        var bare = new DefaultHttpContext();
        bare.Request.Method = "GET";
        var controller = new TestController { ControllerContext = new ControllerContext { HttpContext = bare } };

        var minimal = new Boards().Find(1).ToHttpResult(bare);
        var mvc = new Boards().Find(1).ToActionResult(controller);

        minimal.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<BoardDto>>();
        mvc.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public void In_a_routed_get_the_results_still_show_their_value_and_status()
    {
        var routed = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        routed.Request.Method = "GET";
        routed.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "a routed endpoint"));
        var controller = new TestController { ControllerContext = new ControllerContext { HttpContext = routed } };

        var minimal = new Boards().Find(1).ToHttpResult(routed);
        var mvc = new Boards().Find(1).ToActionResult(controller);

        minimal.Should().BeAssignableTo<IValueHttpResult<BoardDto>>().Which.Value.Should().Be(new BoardDto("Chores"));
        minimal.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(200);
        mvc.Result.Should().BeAssignableTo<OkObjectResult>().Which.Value.Should().Be(new BoardDto("Chores"));
    }
}
