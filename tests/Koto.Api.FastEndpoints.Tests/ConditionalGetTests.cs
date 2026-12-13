using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AwesomeAssertions;
using FastEndpoints;
using Koto.Api.AspNetCore;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Koto.Api.FastEndpoints.Tests;

public sealed record BoardDto(Guid Id, string Title);

public sealed record GetBoardQuery(Guid Id) : IQuery<BoardDto>;

public sealed class GetBoardEndpoint : QueryEndpoint<GetBoardQuery, BoardDto>
{
    public override void Configure()
    {
        Get("/boards/{id}");
        AllowAnonymous();
    }
}

/// <summary>The same query behind an endpoint that turns the conditional GET off.</summary>
[NoConditionalGet]
public sealed class GetLiveBoardEndpoint : QueryEndpoint<GetBoardQuery, BoardDto>
{
    public override void Configure()
    {
        Get("/live-boards/{id}");
        AllowAnonymous();
    }
}

/// <summary>A query sent with POST: its answer is not a GET's.</summary>
public sealed class FindBoardEndpoint : QueryEndpoint<GetBoardQuery, BoardDto>
{
    public override void Configure()
    {
        Post("/boards/find");
        AllowAnonymous();
    }
}

/// <summary>The endpoint says itself how long its answer may be kept.</summary>
public sealed class GetPublicBoardEndpoint : QueryEndpoint<GetBoardQuery, BoardDto>
{
    public override void Configure()
    {
        Get("/public-boards/{id}");
        AllowAnonymous();
        PreProcessor<KeepForAMinute>();
    }

    public sealed class KeepForAMinute : IPreProcessor<GetBoardQuery>
    {
        public Task PreProcessAsync(IPreProcessorContext<GetBoardQuery> context, CancellationToken ct)
        {
            context.HttpContext.Response.Headers.CacheControl = "public, max-age=60";
            return Task.CompletedTask;
        }
    }
}

public sealed record MyBoardRequest(Guid Id);

public sealed class GetMyBoardEndpoint : MappedQueryEndpoint<MyBoardRequest, GetBoardQuery, BoardDto>
{
    public override void Configure()
    {
        Get("/my-boards/{id}");
        AllowAnonymous();
    }

    protected override GetBoardQuery ToQuery(MyBoardRequest request) => new(request.Id);
}

/// <summary>
/// ADR-046: a query endpoint answers a GET with an <c>ETag</c> computed from the body and
/// <c>Cache-Control: private, no-cache</c>; a request whose <c>If-None-Match</c> names that tag gets 304 without a body.
/// A refusal, an answer to another method and an endpoint or a service that turned it off answer as before.
/// </summary>
public class ConditionalGetTests
{
    private static readonly Guid Id = Guid.Parse("4b8f6a35-3a8c-4f7e-9d1e-1f0e3c2b7a10");

    private static readonly string Body = $$"""{"id":"{{Id}}","title":"Chores"}""";

    private static async Task<IHost> StartAsync(string title = "Chores", Action<KotoApiOptions>? configure = null, bool found = true)
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.QueryAsync<BoardDto>(Arg.Any<IQuery<BoardDto>>(), Arg.Any<CancellationToken>())
            .Returns(_ => found
                ? AppResult<BoardDto>.Success(new BoardDto(Id, title))
                : AppResult<BoardDto>.Failure(EnrichedError.From(new TestError("boards.board.not-found", "No such board."))));
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixedTimeProvider.Default));
                    services.AddRouting();
                    services.AddKotoApi(configure);
                    services.AddFastEndpoints(o => o.Assemblies = [typeof(ConditionalGetTests).Assembly]);
                    services.AddScoped(_ => dispatcher);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints());
                }))
            .StartAsync();
    }

    private static Task<HttpResponseMessage> Get(IHost host, string uri, string? ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (ifNoneMatch is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return host.GetTestClient().SendAsync(request);
    }

    // The client reads the header into its parts; on the wire it is "private, no-cache".
    private static readonly CacheControlHeaderValue PrivateAndChecked = new() { Private = true, NoCache = true };

    [Theory]
    [InlineData("/boards/")]
    [InlineData("/my-boards/")]
    public async Task A_get_answers_the_result_with_an_ETag_and_asks_the_client_to_check_before_reuse(string route)
    {
        using var host = await StartAsync();

        var response = await Get(host, route + Id);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentLength.Should().Be(Encoding.UTF8.GetByteCount(Body));
        response.Headers.ETag.Should().NotBeNull();
        response.Headers.ETag!.IsWeak.Should().BeTrue();
        response.Headers.ETag.Tag.Should().MatchRegex("^\"[A-Za-z0-9_-]{22}\"$");
        response.Headers.CacheControl.Should().Be(PrivateAndChecked);
    }

    [Fact]
    public async Task The_same_answer_has_the_same_tag_and_another_answer_another_one()
    {
        using var host = await StartAsync();
        using var renamed = await StartAsync(title: "Errands");

        var first = (await Get(host, $"/boards/{Id}")).Headers.ETag;
        var second = (await Get(host, $"/boards/{Id}")).Headers.ETag;
        var other = (await Get(renamed, $"/boards/{Id}")).Headers.ETag;

        second.Should().Be(first);
        other.Should().NotBe(first);
    }

    [Fact]
    public async Task A_request_that_names_the_tag_gets_304_without_a_body()
    {
        using var host = await StartAsync();
        var tag = (await Get(host, $"/boards/{Id}")).Headers.ETag!;

        var response = await Get(host, $"/boards/{Id}", ifNoneMatch: tag.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        response.Content.Headers.ContentType.Should().BeNull();
        response.Headers.ETag.Should().Be(tag);
        response.Headers.CacheControl.Should().Be(PrivateAndChecked);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("\"another\", {tag}")]
    [InlineData("{strong}")]
    public async Task The_tag_is_compared_weakly_and_among_several(string ifNoneMatch)
    {
        using var host = await StartAsync();
        var tag = (await Get(host, $"/boards/{Id}")).Headers.ETag!;

        var response = await Get(host, $"/boards/{Id}", ifNoneMatch.Replace("{tag}", tag.ToString()).Replace("{strong}", tag.Tag));

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Theory]
    [InlineData("W/\"another\"")]
    [InlineData("not a tag")]
    public async Task A_request_that_names_another_tag_gets_the_body(string ifNoneMatch)
    {
        using var host = await StartAsync();

        var response = await Get(host, $"/boards/{Id}", ifNoneMatch);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Headers.ETag.Should().NotBeNull();
    }

    [Fact]
    public async Task A_stale_tag_gets_the_new_body_and_the_new_tag()
    {
        using var host = await StartAsync();
        using var renamed = await StartAsync(title: "Errands");
        var stale = (await Get(host, $"/boards/{Id}")).Headers.ETag!;

        var response = await Get(renamed, $"/boards/{Id}", ifNoneMatch: stale.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Errands");
        response.Headers.ETag.Should().NotBe(stale);
    }

    [Fact]
    public async Task A_refusal_carries_no_tag_and_is_never_304()
    {
        using var host = await StartAsync(found: false);

        var response = await Get(host, $"/boards/{Id}", ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("boards.board.not-found");
        response.Headers.ETag.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
    }

    [Fact]
    public async Task A_query_sent_with_POST_is_answered_as_before()
    {
        using var host = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/boards/find")
        {
            Content = new StringContent($$"""{"id":"{{Id}}"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Headers.ETag.Should().BeNull();
    }

    [Fact]
    public async Task An_endpoint_marked_NoConditionalGet_answers_as_before()
    {
        using var host = await StartAsync();

        var response = await Get(host, $"/live-boards/{Id}", ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Headers.ETag.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
    }

    [Fact]
    public async Task A_service_that_turned_it_off_answers_as_before()
    {
        using var host = await StartAsync(configure: options => options.ConditionalGet = false);

        var response = await Get(host, $"/boards/{Id}", ifNoneMatch: "*");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
        response.Headers.ETag.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
    }

    [Fact]
    public async Task A_cache_control_the_endpoint_set_itself_stays()
    {
        using var host = await StartAsync();

        var response = await Get(host, $"/public-boards/{Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag.Should().NotBeNull();
        response.Headers.CacheControl.Should().Be(new CacheControlHeaderValue { Public = true, MaxAge = TimeSpan.FromSeconds(60) });
    }
}
