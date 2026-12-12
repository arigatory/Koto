using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Infrastructure.Http;
using NSubstitute;

namespace Koto.Infrastructure.Http.Tests;

// ---------------------------------------------------------------------------
// Test doubles
// ---------------------------------------------------------------------------

file sealed record WeatherDto(string City, double Temperature);

file sealed record ImportReport(bool Success, IReadOnlyList<RowProblem> Errors, int Imported);

file sealed record RowProblem(string Code, string Message);

file sealed class ReportClient(HttpClient http) : ServiceHttpClient(http)
{
    public Task<Result<ImportReport>> ReadAsync(HttpResponseMessage response) =>
        ReadResultAsync<ImportReport>(Task.FromResult(response), CancellationToken.None);

    public Task<Result> ReadWithoutValueAsync(HttpResponseMessage response) =>
        ReadResultAsync(Task.FromResult(response), CancellationToken.None);
}

file sealed class WeatherClient : ServiceHttpClient
{
    public WeatherClient(HttpClient http) : base(http) { }

    public Task<Result<WeatherDto>> ReadAsync(HttpResponseMessage response, CancellationToken ct = default) =>
        ReadResultAsync<WeatherDto>(Task.FromResult(response), ct);

    public Task<Result> ReadWithoutValueAsync(HttpResponseMessage response, CancellationToken ct = default) =>
        ReadResultAsync(Task.FromResult(response), ct);

    public Task<Result<WeatherDto>> SendAsync(Task<HttpResponseMessage> sending, CancellationToken ct = default) =>
        ReadResultAsync<WeatherDto>(sending, ct);
}

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

public sealed class ServiceHttpClientTests
{
    private static HttpClient DummyClient() =>
        new() { BaseAddress = new Uri("https://example.test") };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Bare_dto_success_response_is_deserialized()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadAsync(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new WeatherDto("London", 22.5)),
        });

        result.IsSuccess.Should().BeTrue();
        result.Value.City.Should().Be("London");
    }

    // review4-runtime 3: after ADR-041 a success is the result itself, never an envelope. A result that happens to have
    // "success" and "errors" (an import report, a batch check) is the result, not a refusal and not an empty answer.
    [Theory]
    [InlineData("""{"success":true,"errors":[],"imported":5}""", 5)]
    [InlineData("""{"success":false,"errors":[{"code":"row.invalid","message":"m"}],"imported":4}""", 4)]
    public async Task A_success_is_the_result_even_when_it_looks_like_an_envelope(string body, int imported)
    {
        var client = new ReportClient(DummyClient());

        var withValue = await client.ReadAsync(Json(HttpStatusCode.OK, body));
        var withoutValue = await client.ReadWithoutValueAsync(Json(HttpStatusCode.OK, body));

        withValue.IsSuccess.Should().BeTrue();
        withValue.Value.Imported.Should().Be(imported);
        withoutValue.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Envelope_failure_without_a_value_maps_to_remote_errors()
    {
        var client = new WeatherClient(DummyClient());
        var body = """{"success":false,"result":null,"errors":[{"code":"orders.order.already-cancelled","message":"m","field":null,"details":{}}],"correlationId":null,"timestamp":"2026-11-08T02:11:03+00:00"}""";

        var result = await client.ReadWithoutValueAsync(Json(HttpStatusCode.Conflict, body));

        result.FirstError.Should().BeOfType<RemoteError>().Which.Code.Should().Be("orders.order.already-cancelled");
    }

    [Fact]
    public async Task Empty_success_response_without_a_value_is_Ok()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadWithoutValueAsync(new HttpResponseMessage(HttpStatusCode.NoContent));

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Error_status_without_an_envelope_and_without_a_value_goes_through_the_error_mapping()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadWithoutValueAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        result.FirstError.Should().BeOfType<HttpErrors.ResourceNotFound>();
    }

    [Fact]
    public async Task A_success_with_a_null_result_where_a_value_is_expected_is_a_failure_not_an_exception()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadAsync(Json(HttpStatusCode.OK, "null"));

        result.FirstError.Should().BeOfType<HttpErrors.ResponseEmpty>();
    }

    [Fact]
    public async Task Empty_success_response_where_a_value_is_expected_is_a_failure_not_an_exception()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadAsync(new HttpResponseMessage(HttpStatusCode.NoContent));

        result.FirstError.Should().BeOfType<HttpErrors.ResponseEmpty>();
    }

    [Fact]
    public async Task Envelope_failure_maps_to_remote_errors_with_details()
    {
        var client = new WeatherClient(DummyClient());
        var body = """
            {"success":false,"result":null,
             "errors":[{"code":"identity.otp.too-many-attempts","message":"Too many attempts.","field":null,"details":{"retryAfterSeconds":42}},
                       {"code":"general.value.is-required","message":"Required.","field":"email","details":{}}],
             "correlationId":"c","timestamp":"2026-11-08T02:11:03+00:00"}
            """;

        var result = await client.ReadAsync(Json(HttpStatusCode.UnprocessableEntity, body));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().HaveCount(2);
        var first = result.FirstError.Should().BeOfType<RemoteError>().Subject;
        first.Code.Should().Be("identity.otp.too-many-attempts");
        first.Message.Should().Be("Too many attempts.");
        first.Field.Should().BeNull();
        ((JsonElement)first.Details["retryAfterSeconds"]!).GetInt32().Should().Be(42);
        result.Errors[1].Should().BeOfType<RemoteError>().Which.Field.Should().Be("email");
    }

    [Fact]
    public async Task Remote_error_keeps_field_and_details_when_enriched_again()
    {
        var client = new WeatherClient(DummyClient());
        var body = """{"success":false,"result":null,"errors":[{"code":"identity.otp.too-many-attempts","message":"m","field":"code","details":{"retryAfterSeconds":42}}],"correlationId":null,"timestamp":"2026-11-08T02:11:03+00:00"}""";

        var result = await client.ReadAsync(Json(HttpStatusCode.UnprocessableEntity, body));
        var enriched = EnrichedError.From(result.FirstError);

        enriched.Should().BeOfType<RemoteError>();
        enriched.Field.Should().Be("code");
        ((JsonElement)ErrorDetails.Of(enriched)["retryAfterSeconds"]!).GetInt32().Should().Be(42);
        EnvelopeError.From(enriched).Details.Should().ContainKey("retryAfterSeconds");
    }

    [Fact]
    public async Task Remote_error_without_details_defaults_to_empty()
    {
        var client = new WeatherClient(DummyClient());
        var body = """{"success":false,"result":null,"errors":[{"code":"identity.otp.expired","message":"m","field":null,"details":null}],"correlationId":null,"timestamp":"2026-11-08T02:11:03+00:00"}""";

        var result = await client.ReadAsync(Json(HttpStatusCode.UnprocessableEntity, body));

        result.FirstError.Should().BeOfType<RemoteError>().Which.Details.Should().BeEmpty();
    }

    [Fact]
    public async Task Envelope_error_with_malformed_code_is_kept_as_unknown_remote_error()
    {
        var client = new WeatherClient(DummyClient());
        var body = """{"success":false,"result":null,"errors":[{"code":"Weird Code","message":"m","field":null,"details":{}}],"correlationId":null,"timestamp":"2026-11-08T02:11:03+00:00"}""";

        var result = await client.ReadAsync(Json(HttpStatusCode.BadRequest, body));

        var error = result.FirstError.Should().BeOfType<RemoteError>().Subject;
        error.Code.Should().Be("general.remote.unknown-error");
        error.Details["remoteCode"].Should().Be("Weird Code");
    }

    // rereview-runtime N11: the whole body of a foreign 400 (HTML, a stack trace) became the message our client saw,
    // and general.request.invalid answered our client with 400, as if the client had sent a bad request.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task A_rejection_without_an_envelope_is_a_failed_dependency_that_keeps_the_body_inside(HttpStatusCode status)
    {
        var client = new WeatherClient(DummyClient());
        const string body = "<html><body><pre>System.ArgumentException: city at Weather.Internal.Parse(String) line 42</pre></body></html>";

        var result = await client.ReadAsync(new HttpResponseMessage(status) { Content = new StringContent(body) });

        var error = result.FirstError.Should().BeOfType<HttpErrors.UpstreamFailed>().Subject;
        error.StatusCode.Should().Be((int)status);
        error.Message.Should().NotContain("System.ArgumentException").And.NotContain("<html>");
        new Koto.Api.AspNetCore.KotoApiOptions().StatusCodeFor(error).Should().Be(502);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "general.request.unauthorized", "general.remote.upstream-failed")]
    [InlineData(HttpStatusCode.Forbidden, "general.request.forbidden", "general.remote.upstream-failed")]
    [InlineData(HttpStatusCode.UnsupportedMediaType, "general.media-type.unsupported", "general.remote.upstream-failed")]
    [InlineData(HttpStatusCode.TooManyRequests, "general.request.rate-limited", "general.remote.rate-limited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "general.server.unavailable", "general.remote.upstream-unavailable")]
    public async Task An_envelope_no_endpoint_wrote_maps_by_its_status(HttpStatusCode status, string remote, string code)
    {
        var client = new WeatherClient(DummyClient());
        var body = $$$"""{"success":false,"result":null,"errors":[{"code":"{{{remote}}}","message":"m","field":null,"details":{}}],"correlationId":null,"timestamp":"2026-12-11T00:00:00+00:00"}""";

        var withValue = await client.ReadAsync(Json(status, body));
        var withoutValue = await client.ReadWithoutValueAsync(Json(status, body));

        withValue.FirstError.Code.Should().Be(code);
        withoutValue.FirstError.Code.Should().Be(code);
    }

    [Fact]
    public async Task Non_envelope_404_maps_to_resource_not_found()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("general.resource.not-found");
    }

    [Fact]
    public async Task Non_envelope_500_maps_to_upstream_failed_with_status_detail()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadAsync(Json(HttpStatusCode.InternalServerError, "<html>oops</html>"));

        result.IsFailure.Should().BeTrue();
        var error = result.FirstError.Should().BeOfType<HttpErrors.UpstreamFailed>().Subject;
        error.Code.Should().Be("general.remote.upstream-failed");
        error.StatusCode.Should().Be(500);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "general.remote.upstream-unavailable")]
    [InlineData(HttpStatusCode.GatewayTimeout, "general.remote.upstream-timeout")]
    [InlineData(HttpStatusCode.RequestTimeout, "general.remote.upstream-timeout")]
    [InlineData(HttpStatusCode.BadGateway, "general.remote.upstream-failed")]
    [InlineData(HttpStatusCode.Unauthorized, "general.remote.upstream-failed")]
    [InlineData(HttpStatusCode.TooManyRequests, "general.remote.rate-limited")]
    public async Task Non_envelope_error_status_maps_to_its_remote_error(HttpStatusCode status, string code)
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.ReadAsync(new HttpResponseMessage(status));

        result.FirstError.Code.Should().Be(code);
    }

    [Fact]
    public async Task Rate_limited_keeps_the_remote_retry_after()
    {
        var client = new WeatherClient(DummyClient());
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));

        var result = await client.ReadAsync(response);

        result.FirstError.Should().Be(new HttpErrors.RateLimited(7));
    }

    [Fact]
    public async Task A_transport_failure_while_reading_is_a_failed_result()
    {
        var client = new WeatherClient(DummyClient());

        var result = await client.SendAsync(Task.FromException<HttpResponseMessage>(new Polly.Timeout.TimeoutRejectedException()));

        result.FirstError.Should().Be(new HttpErrors.UpstreamTimeout(null));
    }

    [Fact]
    public async Task An_unexpected_exception_is_not_hidden()
    {
        var client = new WeatherClient(DummyClient());

        var act = () => client.SendAsync(Task.FromException<HttpResponseMessage>(new InvalidOperationException("bug")));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task CorrelationIdHandler_appends_header()
    {
        var accessor = Substitute.For<ICorrelationIdAccessor>();
        accessor.CorrelationId.Returns("trace-abc");

        HttpRequestMessage? captured = null;
        var inner = new DelegateHandler(req =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var handler = new CorrelationIdHandler(accessor) { InnerHandler = inner };
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://x.test") };

        await client.GetAsync("/ping");

        captured!.Headers.TryGetValues("X-Correlation-ID", out var values).Should().BeTrue();
        values!.First().Should().Be("trace-abc");
    }

    [Fact]
    public async Task CorrelationIdHandler_skips_header_when_no_correlation_id()
    {
        var accessor = Substitute.For<ICorrelationIdAccessor>();
        accessor.CorrelationId.Returns((string?)null);

        HttpRequestMessage? captured = null;
        var inner = new DelegateHandler(req =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var handler = new CorrelationIdHandler(accessor) { InnerHandler = inner };
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://x.test") };

        await client.GetAsync("/ping");

        captured!.Headers.Contains("X-Correlation-ID").Should().BeFalse();
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => _fn(req);
    }
}
