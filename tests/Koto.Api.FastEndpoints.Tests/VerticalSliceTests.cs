// A vertical slice: command, handler and endpoint in one file. Both FastEndpoints and Koto.Application declare
// ICommand and ICommandHandler, so a file that imports both namespaces does not compile (CS0104). The slice imports
// Koto's namespaces only: the endpoint base classes come from Koto.Api.FastEndpoints.Endpoints and Configure()
// needs nothing else. A FastEndpoints type that is needed after all goes through an alias — FE.Validator<T>.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using FE = FastEndpoints;

namespace Koto.Api.FastEndpoints.Tests.Slices;

public sealed record ArchiveNoteCommand(Guid NoteId, string Reason) : ICommand<string>;

public sealed class ArchiveNoteHandler : ICommandHandler<ArchiveNoteCommand, string>
{
    public Task<AppResult<string>> HandleAsync(ArchiveNoteCommand command, CancellationToken ct = default) =>
        Task.FromResult<AppResult<string>>($"archived: {command.Reason}");
}

public sealed class ArchiveNoteEndpoint : CommandEndpoint<ArchiveNoteCommand, string>
{
    public override void Configure()
    {
        Post("/notes/{noteId}/archive");
        AllowAnonymous();
    }
}

public sealed class VerticalSliceTests
{
    [Fact]
    public async Task A_slice_in_one_file_compiles_and_answers()
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoApi();
                    FE.MainExtensions.AddFastEndpoints(services, o => o.Filter = t => t == typeof(ArchiveNoteEndpoint));
                    services.AddKotoApplication(o => o.ValidateHandlers = false, typeof(VerticalSliceTests).Assembly);
                })
                .Configure(app =>
                {
                    app.UseKotoApi();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapKotoFastEndpoints());
                }))
            .StartAsync();

        var response = await host.GetTestClient().PostAsJsonAsync($"/notes/{Guid.NewGuid()}/archive", new { reason = "done" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<string>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        envelope!.Result.Should().Be("archived: done");
    }
}
