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

/// <summary>
/// The type of a command is its rule of presence (review-core Ф1): a non-nullable property left out of the body or
/// sent as <c>null</c> is answered with <c>general.value.is-required</c> bound to the field, and the command never
/// reaches the dispatcher. Properties filled from the route stay optional in the body.
/// </summary>
public class StrictBindingEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<IHost> StartAsync(ICqrsDispatcher dispatcher) =>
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
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints());
                }))
            .StartAsync();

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

        response.StatusCode.Should().Be(HttpStatusCode.OK);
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
        present.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_missing_value_inside_a_list_is_named_by_its_path()
    {
        using var host = await StartAsync(Substitute.For<ICqrsDispatcher>());

        var response = await host.GetTestClient().PostAsync("/lines", Json("""{"lines":[{"sku":"A","quantity":1},{"quantity":2}]}"""));

        (await ErrorsOf(response)).Select(e => (e.Code, e.Field)).Should().Equal(("general.value.is-required", "lines[1].sku"));
    }

    [Fact]
    public async Task A_value_of_the_wrong_type_is_a_binding_failure_bound_to_its_field()
    {
        using var host = await StartAsync(Substitute.For<ICqrsDispatcher>());

        var response = await host.GetTestClient().PostAsync("/ping", Json("""{"name":5}"""));

        var error = (await ErrorsOf(response)).Should().ContainSingle().Subject;
        error.Code.Should().Be("validation.binding.failed");
        error.Field.Should().Be("name");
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
