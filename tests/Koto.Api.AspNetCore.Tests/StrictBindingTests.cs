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

[ApiController]
[Route("mvc/rename")]
public sealed class RenameThingController : ControllerBase
{
    [HttpPost]
    public IActionResult Post(RenameThing command) => Ok(command.Name);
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
    [InlineData("/minimal/rename", "general.request.malformed")]
    [InlineData("/mvc/rename", "general.request.malformed")]
    public async Task A_value_of_the_wrong_type_is_a_malformed_request_not_a_fault(string path, string code)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().PostAsync(path, Json("""{"name":5}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web);
        envelope!.Errors.Should().ContainSingle().Which.Code.Should().Be(code);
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
    public void Serialization_is_not_made_strict()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();

        JsonSerializer.Serialize(new RenameThing(null!), options).Should().Contain("\"name\":null");
    }

    [Fact]
    public void Other_json_errors_are_not_reported_as_missing_values()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).UseStrictBinding();
        var exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RenameThing>("""{"name":5}""", options));

        KotoJson.MissingValues(exception).Should().BeNull();
    }

    private sealed record Order(string Customer, IReadOnlyList<Line> Lines);

    private sealed record Line(string Sku, int Quantity);

    private static IReadOnlyList<EnrichedError> Read<T>(string json, JsonSerializerOptions options)
    {
        var exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<T>(json, options));
        return KotoJson.MissingValues(exception) ?? throw new InvalidOperationException(exception.Message);
    }
}
