using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Koto.Api.AspNetCore.Tests;

public class ExceptionResponseTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private class StoreConflictException : Exception;

    private sealed class RowVersionConflictException : StoreConflictException;

    private sealed record StoreConflict() : Error("general.aggregate.conflict", "Someone changed this at the same time; try again.");

    private sealed record ThingGone() : Error("things.thing.not-found", "Gone.");

    [Fact]
    public void An_exception_maps_to_an_error_of_the_catalog_and_the_most_specific_mapping_wins()
    {
        var options = new KotoApiOptions()
            .Map<StoreConflictException>(_ => new StoreConflict())
            .Map<RowVersionConflictException>(_ => new ThingGone());

        options.ErrorFor(new StoreConflictException()).Should().BeOfType<StoreConflict>();
        options.ErrorFor(new RowVersionConflictException()).Should().BeOfType<ThingGone>();
        options.ErrorFor(new InvalidOperationException()).Should().BeNull();
    }

    private static async Task<(IHost Host, RecordingLoggerProvider Logs)> StartAsync(Func<Task> endpoint)
    {
        var logs = new RecordingLoggerProvider();
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureLogging(logging => logging.AddProvider(logs))
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoAspNetCore(o => o
                        .Map<StoreConflictException>(_ => new StoreConflict())
                        .Map<KeyNotFoundException>(_ => new ThingGone()));
                })
                .Configure(app =>
                {
                    app.UseKotoExceptionHandler();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapGet("/throw", async () => { await endpoint(); return Results.Ok(); }));
                }))
            .StartAsync();
        return (host, logs);
    }

    [Fact]
    public async Task A_mapped_exception_is_answered_with_its_error_and_status_and_not_logged_as_a_fault()
    {
        var (host, logs) = await StartAsync(() => throw new StoreConflictException());
        using var _ = host;

        var response = await host.GetTestClient().GetAsync("/throw");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web);
        envelope!.Errors.Should().ContainSingle().Which.Code.Should().Be("general.aggregate.conflict");
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
    }

    // ExceptionHandlerMiddleware rethrows a 404 unless told otherwise; a mapped not-found must reach the client.
    [Fact]
    public async Task A_mapped_not_found_is_answered_with_404()
    {
        var (host, _) = await StartAsync(() => throw new KeyNotFoundException());
        using var __ = host;

        var response = await host.GetTestClient().GetAsync("/throw");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web))!.Errors[0].Code.Should().Be("things.thing.not-found");
    }

    [Fact]
    public async Task An_unexpected_exception_is_a_500_logged_once_as_an_error()
    {
        var (host, logs) = await StartAsync(() => throw new InvalidOperationException("secret details"));
        using var _ = host;

        var response = await host.GetTestClient().GetAsync("/throw");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<object?>>(Web);
        envelope!.Errors.Should().ContainSingle().Which.Code.Should().Be("general.server.internal-error");
        envelope.Errors[0].Message.Should().NotContain("secret");
        logs.Entries.Count(e => e.Level >= LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task A_request_the_client_abandoned_is_not_a_server_fault()
    {
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var logs = new RecordingLoggerProvider();
        var services = new ServiceCollection().AddLogging(l => l.AddProvider(logs)).AddKotoAspNetCore();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), RequestAborted = aborted.Token };
        context.Response.Body = new MemoryStream();

        await KotoExceptionResponse.WriteAsync(context, new OperationCanceledException(aborted.Token), correlationId: null);

        context.Response.StatusCode.Should().Be(KotoExceptionResponse.ClientClosedRequest);
        context.Response.Body.Length.Should().Be(0);
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_cancellation_the_client_did_not_ask_for_is_still_a_fault()
    {
        var services = new ServiceCollection().AddLogging().AddKotoAspNetCore();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();

        await KotoExceptionResponse.WriteAsync(context, new TaskCanceledException("timed out"), correlationId: "c-1");

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }
}

/// <summary>Collects log entries in memory.</summary>
public sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly List<(LogLevel Level, string Category, string Message)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Category, string Message)> Entries
    {
        get { lock (_entries) return _entries.ToList(); }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(RecordingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._entries) owner._entries.Add((logLevel, category, formatter(state, exception)));
        }
    }
}
