using System.Net;
using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Infrastructure.Http.Tests;

public interface IPingApi
{
    Task<HttpResponseMessage> PingAsync();
}

public sealed class PingClient(HttpClient http) : ServiceHttpClient(http), IPingApi
{
    public Task<HttpResponseMessage> PingAsync() => Http.GetAsync(new Uri("/ping", UriKind.Relative));
}

// runtime I12: the default accessor was NullCorrelationIdAccessor — the header never went out.
public sealed class CorrelationPropagationTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task The_correlation_of_the_current_request_goes_out_without_any_wiring()
    {
        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddServiceHttpClient<IPingApi, PingClient>("ping", "https://ping.test");
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => capture));
        await using var provider = services.BuildServiceProvider();

        CorrelationContext.Current = "corr-outgoing";
        try
        {
            using var response = await provider.CreateScope().ServiceProvider.GetRequiredService<IPingApi>().PingAsync();
        }
        finally
        {
            CorrelationContext.Current = null;
        }

        capture.Request!.Headers.GetValues("X-Correlation-ID").Should().ContainSingle().Which.Should().Be("corr-outgoing");
    }
}
