using AwesomeAssertions;
using System.Diagnostics;
using Koto.Api.FastEndpoints.Middleware;
using Koto.Application;
using Microsoft.AspNetCore.Http;

namespace Koto.Api.FastEndpoints.Tests;

public class CorrelationIdMiddlewareTests
{
    private const string Header = "X-Correlation-ID";

    // AsyncLocal flows DOWN into the pipeline, not back to the awaiting test.
    // Read CorrelationContext.Current from inside the RequestDelegate.

    [Fact]
    public async Task Reads_correlation_id_from_request_header()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[Header] = "corr-abc";
        var middleware = new CorrelationIdMiddleware();
        string? captured = null;

        await middleware.InvokeAsync(ctx, _ =>
        {
            captured = CorrelationContext.Current;
            return Task.CompletedTask;
        });

        captured.Should().Be("corr-abc");
    }

    [Fact]
    public async Task Generates_correlation_id_when_header_absent()
    {
        var ctx = new DefaultHttpContext();
        var middleware = new CorrelationIdMiddleware();
        string? captured = null;

        await middleware.InvokeAsync(ctx, _ =>
        {
            captured = CorrelationContext.Current;
            return Task.CompletedTask;
        });

        captured.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Echoes_correlation_id_in_response_header()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[Header] = "corr-xyz";
        var middleware = new CorrelationIdMiddleware();

        await middleware.InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.Response.Headers[Header].ToString().Should().Be("corr-xyz");
    }

    [Fact]
    public async Task Generated_id_matches_response_header()
    {
        var ctx = new DefaultHttpContext();
        var middleware = new CorrelationIdMiddleware();
        string? capturedFromContext = null;

        await middleware.InvokeAsync(ctx, _ =>
        {
            capturedFromContext = CorrelationContext.Current;
            return Task.CompletedTask;
        });

        var responseHeader = ctx.Response.Headers[Header].ToString();
        responseHeader.Should().NotBeNullOrEmpty();
        responseHeader.Should().Be(capturedFromContext);
    }

    // runtime I12: without a header the id was a random GUID that matched nothing in the traces.
    [Fact]
    public async Task Without_a_header_the_trace_id_of_the_request_is_the_correlation_id()
    {
        var ctx = new DefaultHttpContext();
        var middleware = new CorrelationIdMiddleware();
        using var request = new Activity("POST /orders").SetIdFormat(ActivityIdFormat.W3C).Start();
        string? captured = null;

        await middleware.InvokeAsync(ctx, _ =>
        {
            captured = CorrelationContext.Current;
            return Task.CompletedTask;
        });

        captured.Should().Be(request.TraceId.ToHexString());
        ctx.Response.Headers[Header].ToString().Should().Be(captured);
    }

    // runtime I12: two CorrelationContext classes, two ICorrelationIdAccessor interfaces.
    [Fact]
    public async Task The_request_id_is_what_the_one_library_accessor_returns()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[Header] = "corr-one";
        string? captured = null;

        await new CorrelationIdMiddleware().InvokeAsync(ctx, _ =>
        {
            captured = new CorrelationIdAccessor().CorrelationId;
            return Task.CompletedTask;
        });

        captured.Should().Be("corr-one");
    }
}
