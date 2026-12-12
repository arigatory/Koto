using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Middleware;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Tests;

public class CorrelationIdMiddlewareTests
{
    [Fact]
    public void Before_puts_the_envelope_correlation_into_the_one_library_context()
    {
        CorrelationContext.Current = null;

        CorrelationIdMiddleware.Before(new Envelope { CorrelationId = "corr-abc" });

        CorrelationContext.Current.Should().Be("corr-abc");
        new CorrelationIdAccessor().CorrelationId.Should().Be("corr-abc");
        CorrelationContext.Current = null;
    }

    // IMessageBus.InvokeAsync from a request runs the handler inline: Wolverine stamped the envelope with the
    // trace id, but the request's id (X-Correlation-ID from the client) is the one to keep.
    [Fact]
    public void Before_keeps_the_explicit_id_of_the_calling_flow()
    {
        CorrelationContext.Current = "corr-request";

        CorrelationIdMiddleware.Before(new Envelope { CorrelationId = "trace-id-guess" });

        CorrelationContext.Current.Should().Be("corr-request");
        CorrelationContext.Current = null;
    }
}
