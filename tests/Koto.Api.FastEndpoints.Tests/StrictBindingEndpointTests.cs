using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using FastEndpoints;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using App = Koto.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Koto.Api.FastEndpoints.Tests;

public sealed record SetQuantityCommand(Guid Id, int Quantity, string? Note = null) : App.ICommand;

public sealed class SetQuantityEndpoint : CommandEndpoint<SetQuantityCommand>
{
    public override void Configure()
    {
        Post("/things/{id}/quantity");
        AllowAnonymous();
    }
}

public sealed record OrderLineRequest(string Sku, int Quantity);

public sealed record PlaceLinesCommand(IReadOnlyList<OrderLineRequest> Lines) : App.ICommand;

public sealed class PlaceLinesEndpoint : CommandEndpoint<PlaceLinesCommand>
{
    public override void Configure()
    {
        Post("/lines");
        AllowAnonymous();
    }
}

public sealed record NoteCommand(Guid Id, string? Note) : App.ICommand;

public sealed class NoteEndpoint : CommandEndpoint<NoteCommand>
{
    public override void Configure()
    {
        Post("/notes");
        AllowAnonymous();
    }
}

public sealed record TagCommand(List<string> Tags) : App.ICommand;

public sealed class TagEndpoint : CommandEndpoint<TagCommand>
{
    public override void Configure()
    {
        Post("/tags");
        AllowAnonymous();
    }
}

public sealed class RetitleCommand : App.ICommand
{
    public string Name { get; init; } = default!;
    public string Comment { get; init; } = "";
}

public sealed class RetitleEndpoint : CommandEndpoint<RetitleCommand>
{
    public override void Configure()
    {
        Post("/retitle");
        AllowAnonymous();
    }
}

public sealed record SearchCommand(string Text, bool DryRun) : App.ICommand;

public sealed class SearchEndpoint : CommandEndpoint<SearchCommand>
{
    public override void Configure()
    {
        Post("/search");
        AllowAnonymous();
    }
}

public sealed record AttributesCommand(Dictionary<string, string> Attrs) : App.ICommand;

public sealed class AttributesEndpoint : CommandEndpoint<AttributesCommand>
{
    public override void Configure()
    {
        Post("/attributes");
        AllowAnonymous();
    }
}

public sealed record FindThingsQuery(string Status, int Page, string? Tag, int Size = 20) : IQuery<int>
{
    [BindFrom("q")]
    public string Text { get; init; } = "";
}

public sealed class FindThingsEndpoint : QueryEndpoint<FindThingsQuery, int>
{
    public override void Configure()
    {
        Get("/things");
        AllowAnonymous();
    }
}

/// <summary>
/// The type of a command is its rule of presence (review-core Ф1): a non-nullable property left out of the body or
/// sent as <c>null</c> is answered with <c>general.value.is-required</c> bound to the field, and the command never
/// reaches the dispatcher. Properties filled from the route stay optional in the body.
/// </summary>
public class StrictBindingEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<IHost> StartAsync(ICqrsDispatcher dispatcher, Action<Config>? configure = null) =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoApi();
                    services.AddFastEndpoints(o => o.Assemblies = [typeof(StrictBindingEndpointTests).Assembly]);
                    services.AddScoped(_ => dispatcher);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints(configure));
                }))
            .StartAsync();

    private static ICqrsDispatcher Accepting()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        return dispatcher;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<IReadOnlyList<EnvelopeError>> ErrorsOf(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web);
        envelope!.Success.Should().BeFalse();
        return envelope.Errors;
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"name":null}""")]
    public async Task A_missing_or_null_value_is_required_with_its_field(string body)
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/ping", Json(body));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        error.Code.Should().Be("general.value.is-required");
        error.Field.Should().Be("name");
        await dispatcher.DidNotReceiveWithAnyArgs().SendAsync<string>(default!, default);
    }

    [Fact]
    public async Task Route_and_body_together_bind_and_the_route_value_is_not_required_in_the_body()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);
        var id = Guid.NewGuid();

        var response = await host.GetTestClient().PostAsync($"/things/{id}/rename", Json("""{"name":"Chair"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await dispatcher.Received(1).SendAsync(Arg.Is<RenameCommand>(c => c.Id == id && c.Name == "Chair"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Route_and_body_with_the_body_value_missing_is_required()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync($"/things/{Guid.NewGuid()}/rename", Json("{}"));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "name"));
    }

    [Fact]
    public async Task A_missing_value_type_is_required_too_and_a_nullable_one_is_not()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.SendAsync(Arg.Any<App.ICommand>(), Arg.Any<CancellationToken>()).Returns(AppResult.Ok);
        using var host = await StartAsync(dispatcher);
        var client = host.GetTestClient();

        var missing = await client.PostAsync($"/things/{Guid.NewGuid()}/quantity", Json("{}"));
        var present = await client.PostAsync($"/things/{Guid.NewGuid()}/quantity", Json("""{"quantity":3}"""));

        (await ErrorsOf(missing)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "quantity"));
        present.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_missing_value_inside_a_list_is_named_by_its_path()
    {
        using var host = await StartAsync(Substitute.For<ICqrsDispatcher>());

        var response = await host.GetTestClient().PostAsync("/lines", Json("""{"lines":[{"sku":"A","quantity":1},{"quantity":2}]}"""));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "lines[1].sku"));
    }

    [Fact]
    public async Task A_nullable_parameter_without_a_default_may_be_absent()
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/notes", Json($$"""{"id":"{{Guid.NewGuid()}}"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await dispatcher.Received(1).SendAsync(Arg.Is<NoteCommand>(c => c.Note == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_null_element_of_a_list_of_non_nullable_values_is_required_with_its_index()
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/tags", Json("""{"tags":["a",null]}"""));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "tags[1]"));
        await dispatcher.DidNotReceiveWithAnyArgs().SendAsync(default(App.ICommand)!, default);
    }

    [Fact]
    public async Task A_non_nullable_init_property_left_out_is_required()
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);
        var client = host.GetTestClient();

        var missing = await client.PostAsync("/retitle", Json("{}"));
        var present = await client.PostAsync("/retitle", Json("""{"name":"n"}"""));

        (await ErrorsOf(missing)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "name"));
        present.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_value_from_the_query_string_is_not_required_in_the_body()
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);
        var client = host.GetTestClient();

        var fromQuery = await client.PostAsync("/search?dryRun=true", Json("""{"text":"tea"}"""));
        var nowhere = await client.PostAsync("/search", Json("""{"text":"tea"}"""));

        fromQuery.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await dispatcher.Received(1).SendAsync(Arg.Is<SearchCommand>(c => c.Text == "tea" && c.DryRun), Arg.Any<CancellationToken>());
        (await ErrorsOf(nowhere)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "dryRun"));
    }

    [Fact]
    public async Task A_host_with_its_own_endpoint_configurator_keeps_the_Koto_defaults()
    {
        var dispatcher = Accepting();
        var configured = 0;
        using var host = await StartAsync(dispatcher, c => c.Endpoints.Configurator = _ => Interlocked.Increment(ref configured));
        var client = host.GetTestClient();
        var id = Guid.NewGuid();

        var routeAndBody = await client.PostAsync($"/things/{id}/rename", Json("""{"name":"Chair"}"""));
        var routeOnly = await client.PostAsync($"/things/{id}/archive", content: null);

        routeAndBody.StatusCode.Should().Be(HttpStatusCode.NoContent);
        routeOnly.StatusCode.Should().Be(HttpStatusCode.NoContent);
        configured.Should().BePositive("the host's own configurator still runs");
    }

    [Fact]
    public async Task A_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field()
    {
        using var host = await StartAsync(Substitute.For<ICqrsDispatcher>());

        var response = await host.GetTestClient().PostAsync("/ping", Json("""{"name":5}"""));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.request.malformed", "name"));
    }

    [Fact]
    public async Task A_broken_document_is_a_malformed_request_bound_to_no_field()
    {
        using var host = await StartAsync(Substitute.For<ICqrsDispatcher>());

        var response = await host.GetTestClient().PostAsync("/ping", Json("""{"name":"""));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.request.malformed", null));
    }

    // ── review3-core Н-1: a body that is the JSON literal null ─────────────────

    [Theory]
    [InlineData("/ping")]
    [InlineData("/things/{0}/rename")]
    [InlineData("/retitle")]
    public async Task A_null_body_is_a_malformed_request_and_never_reaches_the_handler(string route)
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync(string.Format(route, Guid.NewGuid()), Json("null"));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.request.malformed", (string?)null));
        dispatcher.ReceivedCalls().Should().BeEmpty();
    }

    // ── review3-core Н-3: a route or query value of the wrong type ─────────────

    [Fact]
    public async Task A_route_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field()
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/things/not-a-guid/quantity", Json("""{"quantity":1}"""));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.request.malformed", "id"));
        error.Message.Should().NotContain("not-a-guid", "the reader's own text does not go to the client");
        dispatcher.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_query_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().GetAsync("/things?status=new&page=x");

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.request.malformed", "page"));
        dispatcher.ReceivedCalls().Should().BeEmpty();
    }

    // ── review3-core Н-4: values of a dictionary, a GET's query string ─────────

    [Fact]
    public async Task A_null_value_of_a_dictionary_of_non_nullable_values_is_required_with_its_key()
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().PostAsync("/attributes", Json("""{"attrs":{"a":"1","b":null}}"""));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "attrs[b]"));
        dispatcher.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("/things?page=2", "status")]
    [InlineData("/things?status=new", "page")]
    [InlineData("/things", "status,page")]
    public async Task A_query_value_a_get_must_carry_is_required(string uri, string fields)
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().GetAsync(uri);

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should()
            .Equal(fields.Split(',').Select(field => ("general.value.is-required", (string?)field)));
        dispatcher.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_get_with_every_value_it_must_carry_is_dispatched_and_the_optional_ones_may_be_absent()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.QueryAsync<int>(Arg.Any<IQuery<int>>(), Arg.Any<CancellationToken>()).Returns(AppResult<int>.Success(3));
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().GetAsync("/things?status=new&page=2&q=tea");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await dispatcher.Received(1).QueryAsync<int>(
            Arg.Is<FindThingsQuery>(q => q.Status == "new" && q.Page == 2 && q.Tag == null && q.Size == 20 && q.Text == "tea"),
            Arg.Any<CancellationToken>());
    }

    // ── review4-core Н4-4: a client that sends "Content-Type: application/json" on every request ─────────

    // An empty body with the JSON header: Content-Length 0, or no length at all (what a fetch helper sends on a GET).
    private static HttpRequestMessage EmptyJson(HttpMethod method, string uri, bool withLength)
    {
        var request = new HttpRequestMessage(method, uri)
        {
            Content = withLength ? new ByteArrayContent([]) : new StreamContent(new NoLengthStream()),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return request;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_get_with_the_json_header_and_no_body_reads_the_query_string(bool withLength)
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.QueryAsync<int>(Arg.Any<IQuery<int>>(), Arg.Any<CancellationToken>()).Returns(AppResult<int>.Success(3));
        using var host = await StartAsync(dispatcher);
        var client = host.GetTestClient();

        var complete = await client.SendAsync(EmptyJson(HttpMethod.Get, "/things?status=new&page=2", withLength));
        var missing = await client.SendAsync(EmptyJson(HttpMethod.Get, "/things?page=2", withLength));

        complete.StatusCode.Should().Be(HttpStatusCode.OK, await complete.Content.ReadAsStringAsync());
        await dispatcher.Received(1).QueryAsync<int>(
            Arg.Is<FindThingsQuery>(q => q.Status == "new" && q.Page == 2 && q.Size == 20), Arg.Any<CancellationToken>());
        (await ErrorsOf(missing)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "status"));
    }

    [Theory]
    [InlineData("/reset", true)]
    [InlineData("/reset", false)]
    [InlineData("/things/{id}/archive", true)]
    [InlineData("/things/{id}/archive", false)]
    public async Task A_command_with_nothing_in_the_body_takes_the_json_header_and_no_body(string route, bool withLength)
    {
        var dispatcher = Accepting();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().SendAsync(
            EmptyJson(HttpMethod.Post, route.Replace("{id}", Guid.NewGuid().ToString(), StringComparison.Ordinal), withLength));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        dispatcher.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task A_command_that_reads_a_body_still_refuses_an_empty_one()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        using var host = await StartAsync(dispatcher);

        var response = await host.GetTestClient().SendAsync(EmptyJson(HttpMethod.Post, "/ping", withLength: true));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.request.malformed", (string?)null));
        dispatcher.ReceivedCalls().Should().BeEmpty();
    }

    // An empty stream that does not tell its length: the request goes without Content-Length.
    private sealed class NoLengthStream : MemoryStream
    {
        public override bool CanSeek => false;
    }
}

/// <summary>Exceptions through <c>UseKotoApi()</c>: mapped ones answer with their error, the correlation id travels.</summary>
public class ExceptionEndpointTests
{
    private sealed class StoreConflictException : Exception;

    private sealed record StoreConflict() : Koto.Domain.Error("general.aggregate.conflict", "Changed at the same time; try again.");

    [Fact]
    public async Task A_mapped_exception_answers_with_its_error_and_the_correlation_id()
    {
        var dispatcher = Substitute.For<ICqrsDispatcher>();
        dispatcher.QueryAsync<int>(Arg.Any<IQuery<int>>(), Arg.Any<CancellationToken>())
            .Returns<AppResult<int>>(_ => throw new StoreConflictException());
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoApi(o => o.Map<StoreConflictException>(_ => new StoreConflict()));
                    services.AddFastEndpoints(o => o.Assemblies = [typeof(ExceptionEndpointTests).Assembly]);
                    services.AddScoped(_ => dispatcher);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints());
                }))
            .StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/boom");
        request.Headers.Add("X-Correlation-ID", "corr-409");

        var response = await host.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        envelope!.Errors.Should().ContainSingle().Which.Code.Should().Be("general.aggregate.conflict");
        envelope.CorrelationId.Should().Be("corr-409");
    }
}
