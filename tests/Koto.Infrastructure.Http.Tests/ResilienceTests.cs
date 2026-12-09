using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace Koto.Infrastructure.Http.Tests;

public interface IPayments
{
    Task<Result> ChargeAsync(CancellationToken ct);
    Task<Result> ChargeOnceAsync(string paymentId, CancellationToken ct);
    Task<Result<string>> StatusAsync(CancellationToken ct);
}

public sealed class PaymentsClient(HttpClient http) : ServiceHttpClient(http), IPayments
{
    public Task<Result> ChargeAsync(CancellationToken ct) =>
        ReadResultAsync(Http.PostAsync("/charges", JsonContent.Create(new { amount = 100 }), ct), ct);

    public Task<Result> ChargeOnceAsync(string paymentId, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/charges") { Content = JsonContent.Create(new { amount = 100 }) }
            .WithIdempotencyKey(paymentId);
        return ReadResultAsync(Http.SendAsync(request, ct), ct);
    }

    public Task<Result<string>> StatusAsync(CancellationToken ct) =>
        ReadResultAsync<string>(Http.GetAsync("/status", ct), ct);
}

public sealed class ResilienceTests
{
    private sealed class Server : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public required Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; init; }

        public static Server Answering(HttpStatusCode status) =>
            new() { Respond = (_, _) => Task.FromResult(new HttpResponseMessage(status)) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Respond(request, ct);
        }
    }

    private static ServiceProvider Provider(Server server, Action<ServiceHttpClientOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddServiceHttpClient<IPayments, PaymentsClient>("payments", "http://payments.test", configure);
        services.AddHttpClient("payments").ConfigurePrimaryHttpMessageHandler(() => server);
        return services.BuildServiceProvider();
    }

    private static IPayments Client(Server server, Action<ServiceHttpClientOptions>? configure = null) =>
        Provider(server, configure).CreateScope().ServiceProvider.GetRequiredService<IPayments>();

    private static void FastRetries(ServiceHttpClientOptions o) => o.Resilience = r => r.Retry.Delay = TimeSpan.Zero;

    [Fact]
    public async Task A_POST_answered_with_503_reaches_the_server_once()
    {
        var server = Server.Answering(HttpStatusCode.ServiceUnavailable);

        var result = await Client(server, FastRetries).ChargeAsync(default);

        server.Calls.Should().Be(1);
        result.FirstError.Should().Be(new HttpErrors.UpstreamUnavailable(503));
    }

    [Fact]
    public async Task A_POST_with_an_idempotency_key_is_retried_with_the_same_key()
    {
        var keys = new List<string>();
        var server = new Server
        {
            Respond = (request, _) =>
            {
                lock (keys) keys.Add(request.Headers.GetValues(IdempotencyKey.HeaderName).Single());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            },
        };

        _ = await Client(server, FastRetries).ChargeOnceAsync("payment-42", default);

        server.Calls.Should().Be(4);
        keys.Should().AllBe("payment-42");
    }

    [Fact]
    public async Task A_GET_answered_with_503_is_retried()
    {
        var server = Server.Answering(HttpStatusCode.ServiceUnavailable);

        _ = await Client(server, FastRetries).StatusAsync(default);

        server.Calls.Should().Be(4);
    }

    [Fact]
    public async Task A_hanging_call_is_a_timeout_result_not_an_exception()
    {
        var server = new Server { Respond = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); } };
        var client = Client(server, o => o.Resilience = r =>
        {
            r.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(100);
            r.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(300);
            r.Retry.Delay = TimeSpan.Zero;
        });

        var result = await client.StatusAsync(default);

        result.FirstError.Should().Be(new HttpErrors.UpstreamTimeout(null));
    }

    [Fact]
    public async Task A_refused_connection_is_an_unavailable_result()
    {
        var server = new Server { Respond = (_, _) => throw new HttpRequestException("Connection refused") };

        var result = await Client(server, FastRetries).StatusAsync(default);

        result.FirstError.Should().Be(new HttpErrors.UpstreamUnavailable(null));
    }

    [Fact]
    public async Task An_open_circuit_is_an_unavailable_result()
    {
        var server = Server.Answering(HttpStatusCode.InternalServerError);
        var client = Client(server, o => o.Resilience = r =>
        {
            r.Retry.MaxRetryAttempts = 1;
            r.Retry.Delay = TimeSpan.Zero;
            r.CircuitBreaker.MinimumThroughput = 2;
            r.CircuitBreaker.FailureRatio = 0.5;
        });

        _ = await client.StatusAsync(default); // two failures open the circuit
        var calls = server.Calls;
        var result = await client.StatusAsync(default);

        server.Calls.Should().Be(calls, "an open circuit does not call the server");
        result.FirstError.Should().Be(new HttpErrors.UpstreamUnavailable(null));
    }

    [Fact]
    public async Task Cancellation_by_the_caller_is_thrown()
    {
        var server = new Server { Respond = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); } };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = () => Client(server).StatusAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Default_timeouts_stay_well_under_30_seconds()
    {
        using var provider = Provider(Server.Answering(HttpStatusCode.OK));

        var options = provider.GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>().Get("payments-standard");

        options.AttemptTimeout.Timeout.Should().Be(TimeSpan.FromSeconds(3));
        options.TotalRequestTimeout.Timeout.Should().Be(TimeSpan.FromSeconds(10));
    }
}
