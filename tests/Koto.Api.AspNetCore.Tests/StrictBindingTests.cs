using System.Net;
using System.Net.Http.Json;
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

public sealed record RenameThing(string Name, string? Note = null);

/// <summary>Nullable parameters written without <c>= null</c>: the type alone says they may be absent.</summary>
public sealed record NoteThing(Guid Id, string? Note, int? Copies);

public sealed record TagThings(List<string> Tags, List<string?> Labels);

/// <summary>A command written as a class with init properties instead of a positional record.</summary>
public sealed class RetitleThing
{
    public string Name { get; init; } = default!;
    public required string Title { get; init; }
    public string Comment { get; init; } = "";
    public string? Note { get; init; }
    public int Version { get; init; }
}

[ApiController]
[Route("mvc/rename")]
public sealed class RenameThingController : ControllerBase
{
    [HttpPost]
    public IActionResult Post(RenameThing command) => Ok(command.Name);

    [HttpPost("/mvc/note")]
    public IActionResult Note(NoteThing command) => Ok(command.Note ?? "<none>");

    [HttpPost("/mvc/tags")]
    public IActionResult Tags(TagThings command) => Ok(command.Tags.Count);

    [HttpPost("/mvc/retitle")]
    public IActionResult Retitle(RetitleThing command) => Ok(command.Name);
}

/// <summary>
/// A non-nullable property of a command is required: a request that leaves it out or sends <c>null</c> is answered
/// with <c>general.value.is-required</c> bound to the field, and the handler never sees the <c>null</c>.
/// </summary>
public class StrictBindingTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<IHost> StartAsync()
    {
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoAspNetCore();
                    services.AddControllers().AddApplicationPart(typeof(StrictBindingTests).Assembly);
                })
                .Configure(app =>
                {
                    app.UseKotoExceptionHandler();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapPost("/minimal/rename", (RenameThing command) => Results.Ok(command.Name));
                        endpoints.MapPost("/minimal/note", (NoteThing command) => Results.Ok(command.Note ?? "<none>"));
                        endpoints.MapPost("/minimal/tags", (TagThings command) => Results.Ok(command.Tags.Count));
                        endpoints.MapPost("/minimal/retitle", (RetitleThing command) => Results.Ok(command.Name));
                        endpoints.MapControllers();
                    });
                }))
            .StartAsync();
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("/minimal/rename", "{}")]
    [InlineData("/minimal/rename", """{"name":null}""")]
    [InlineData("/mvc/rename", "{}")]
    [InlineData("/mvc/rename", """{"name":null}""")]
    public async Task A_missing_or_null_required_value_is_answered_with_the_field(string path, string body)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(path, Json(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web);
        envelope!.Success.Should().BeFalse();
        var error = envelope.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("general.value.is-required");
        error.Field.Should().Be("name");
    }

    [Theory]
    [InlineData("/minimal/rename")]
    [InlineData("/mvc/rename")]
    public async Task A_value_that_may_be_absent_stays_optional(string path)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(path, Json("""{"name":"x","note":null}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/minimal/note")]
    [InlineData("/mvc/note")]
    public async Task A_nullable_parameter_without_a_default_may_be_absent(string path)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(path, Json($$"""{"id":"{{Guid.NewGuid()}}"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("<none>");
    }

    [Theory]
    [InlineData("/minimal/tags")]
    [InlineData("/mvc/tags")]
    public async Task A_null_element_of_a_list_of_non_nullable_values_is_required_with_its_index(string path)
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        var withNull = await client.PostAsync(path, Json("""{"tags":["a",null],"labels":[]}"""));
        var nullLabel = await client.PostAsync(path, Json("""{"tags":["a"],"labels":["x",null]}"""));

        var error = (await ErrorsOf(withNull)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.value.is-required", "tags[1]"));
        nullLabel.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/minimal/retitle")]
    [InlineData("/mvc/retitle")]
    public async Task Init_properties_of_a_class_command_follow_the_same_rule(string path)
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        var empty = await client.PostAsync(path, Json("{}"));
        var nameMissing = await client.PostAsync(path, Json("""{"title":"t"}"""));
        var complete = await client.PostAsync(path, Json("""{"title":"t","name":"n"}"""));

        (await ErrorsOf(empty)).Select(e => (e.Code, e.Field)).Should().Contain(("general.value.is-required", "title"));
        (await ErrorsOf(nameMissing)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "name"));
        complete.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/minimal/rename")]
    [InlineData("/mvc/rename")]
    public async Task A_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field(string path)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(path, Json("""{"name":5}"""));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.request.malformed", "name"));
        error.Message.Should().NotContain("System.String", "the serializer's internals are not the client's business");
    }

    [Theory]
    [InlineData("/minimal/rename")]
    [InlineData("/mvc/rename")]
    public async Task A_broken_document_is_a_malformed_request_bound_to_no_field(string path)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(path, Json("""{"name":"""));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        (error.Code, error.Field).Should().Be(("general.request.malformed", null));
    }

    private static async Task<IReadOnlyList<EnvelopeError>> ErrorsOf(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web);
        envelope!.Success.Should().BeFalse();
        return envelope.Errors;
    }

    [Fact]
    public void Several_missing_values_and_nested_paths_are_named()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();

        var missing = Read<Order>("""{"lines":[{"quantity":1}]}""", options);
        var nulls = Read<Order>("""{"customer":null,"lines":[]}""", options);

        missing.Select(e => (e.Code, e.Field)).Should().Equal(
            ("general.value.is-required", "lines[0].sku"));
        nulls.Select(e => (e.Code, e.Field)).Should().Equal(
            ("general.value.is-required", "customer"));
        Read<Order>("{}", options).Select(e => e.Field).Should().BeEquivalentTo(["customer", "lines"]);
    }

    [Fact]
    public void Null_elements_are_named_by_their_path_at_any_depth()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();

        var nested = Read<Basket>("""{"items":[{"tags":["a"]},{"tags":["b",null,null]}],"codes":["x"]}""", options);
        var array = Read<Basket>("""{"items":[],"codes":[null]}""", options);

        nested.Select(e => (e.Code, e.Field)).Should().Equal(
            ("general.value.is-required", "items[1].tags[1]"),
            ("general.value.is-required", "items[1].tags[2]"));
        array.Select(e => e.Field).Should().Equal("codes[0]");
        JsonSerializer.Deserialize<Basket>("""{"items":[{"tags":[]}],"codes":[],"notes":[null]}""", options)!
            .Notes.Should().Equal([null]);
    }

    [Fact]
    public void A_null_value_of_a_dictionary_of_non_nullable_values_is_named_by_its_key()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();

        var nulls = Read<Attributes>("""{"values":{"a":"1","b":null},"labels":{"c":null}}""", options);

        nulls.Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "values[b]"));
    }

    private sealed record Attributes(Dictionary<string, string> Values, IReadOnlyDictionary<string, string?> Labels);

    private sealed record Basket(IReadOnlyList<Item> Items, string[] Codes, List<string?>? Notes);

    private sealed record Item(IEnumerable<string> Tags);

    [Fact]
    public void Serialization_is_not_made_strict()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();

        JsonSerializer.Serialize(new RenameThing(null!), options).Should().Contain("\"name\":null");
    }

    [Fact]
    public void A_value_of_the_wrong_type_is_not_reported_as_a_missing_value()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();
        var exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RenameThing>("""{"name":5}""", options));

        KotoJson.ErrorsFor(exception).Select(e => (e.Code, e.Field)).Should().Equal(("general.request.malformed", "name"));
    }

    private sealed record Order(string Customer, IReadOnlyList<Line> Lines);

    private sealed record Line(string Sku, int Quantity);

    private static IReadOnlyList<EnrichedError> Read<T>(string json, JsonSerializerOptions options)
    {
        var exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<T>(json, options));
        return KotoJson.ErrorsFor(exception);
    }
}
