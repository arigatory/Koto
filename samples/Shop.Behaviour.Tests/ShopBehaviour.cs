using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Shop.Behaviour.Tests;

/// <summary>
/// What the shop does, told over HTTP. The scenarios know nothing about how the shop is built, so the same
/// class runs against both implementations.
/// </summary>
/// <typeparam name="TApp">Any type of the web application under test.</typeparam>
public abstract class ShopBehaviour<TApp> : IDisposable
    where TApp : class
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly WebApplicationFactory<TApp> _app;
    private readonly HttpClient _http;
    private readonly Clock _clock = new(Noon);

    protected ShopBehaviour()
    {
        _app = new WebApplicationFactory<TApp>().WithWebHostBuilder(host =>
            host.ConfigureServices(services => services.AddSingleton<TimeProvider>(_clock)));
        _http = _app.CreateClient();
    }

    public void Dispose()
    {
        _http.Dispose();
        _app.Dispose();
    }

    // ── Customers ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Registering_a_customer_answers_with_the_new_id()
    {
        var reply = await Post("/customers", new { email = "ann@example.com" });

        reply.Status.Should().Be(HttpStatusCode.OK);
        reply.Result.GetGuid().Should().NotBeEmpty();
    }

    // Registering needs an email: that is the rule of the request. What an email is, is the rule of Email.
    [Fact]
    public async Task Registering_without_an_email_names_the_missing_field()
    {
        var reply = await Post("/customers", new { });

        reply.Status.Should().Be(HttpStatusCode.BadRequest);
        reply.Success.Should().BeFalse();
        reply.Errors.Should().ContainSingle();
        reply.Errors[0].Code.Should().Be("general.value.is-required");
        reply.Errors[0].Field.Should().Be("email");
    }

    [Theory]
    [InlineData("")]
    [InlineData("ann.example.com")]
    public async Task Registering_with_something_that_is_not_an_email_names_the_field_and_the_rule(string text)
    {
        var reply = await Post("/customers", new { email = text });

        reply.Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        reply.Errors.Should().ContainSingle();
        reply.Errors[0].Code.Should().Be("shop.email.malformed");
        reply.Errors[0].Field.Should().Be("email");
    }

    [Fact]
    public async Task An_email_address_can_be_registered_only_once()
    {
        await Post("/customers", new { email = "ann@example.com" });

        var reply = await Post("/customers", new { email = "Ann@Example.com" });

        reply.Status.Should().Be(HttpStatusCode.Conflict);
        reply.Errors[0].Code.Should().Be("shop.email.already-registered");
        reply.Errors[0].Field.Should().Be("email");
        reply.Errors[0].Details.GetProperty("email").GetString().Should().Be("ann@example.com");
    }

    [Fact]
    public async Task Staff_cannot_register_as_customers()
    {
        var reply = await Post("/customers", new { email = "kate@shop.example" });

        reply.Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        reply.Errors.Should().ContainSingle();
        reply.Errors[0].Code.Should().Be("shop.customer.staff-address");
        reply.Errors[0].Field.Should().Be("email");
    }

    // ── Placing an order ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_placed_order_can_be_read_back()
    {
        var customer = await RegisteredCustomer();

        var placed = await Post("/orders", new { customerId = customer, lines = new[] { new { product = "Green tea", quantity = 2 } } });
        var order = await Get($"/orders/{placed.Result.GetGuid()}");

        placed.Status.Should().Be(HttpStatusCode.OK);
        order.Status.Should().Be(HttpStatusCode.OK);
        order.Result.GetProperty("customerId").GetGuid().Should().Be(customer);
        order.Result.GetProperty("isCancelled").GetBoolean().Should().BeFalse();
        order.Result.GetProperty("placedAt").GetDateTimeOffset().Should().Be(Noon);
        order.Result.GetProperty("lines")[0].GetProperty("product").GetString().Should().Be("Green tea");
        order.Result.GetProperty("lines")[0].GetProperty("quantity").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task An_order_for_an_unknown_customer_is_refused()
    {
        var stranger = Guid.NewGuid();

        var reply = await Post("/orders", new { customerId = stranger, lines = new[] { new { product = "Green tea", quantity = 1 } } });

        reply.Status.Should().Be(HttpStatusCode.NotFound);
        reply.Errors[0].Code.Should().Be("shop.customer.not-found");
        reply.Errors[0].Details.GetProperty("customerId").GetGuid().Should().Be(stranger);
    }

    // Lines left out of the request is the request's mistake; an empty list is the order's rule.
    [Fact]
    public async Task An_order_request_without_lines_names_the_missing_field()
    {
        var customer = await RegisteredCustomer();

        var reply = await Post("/orders", new { customerId = customer });

        reply.Status.Should().Be(HttpStatusCode.BadRequest);
        reply.Errors.Should().ContainSingle();
        reply.Errors[0].Code.Should().Be("general.value.is-required");
        reply.Errors[0].Field.Should().Be("lines");
    }

    [Fact]
    public async Task An_order_needs_at_least_one_line()
    {
        var customer = await RegisteredCustomer();

        var reply = await Post("/orders", new { customerId = customer, lines = Array.Empty<object>() });

        reply.Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        reply.Errors.Should().ContainSingle().Which.Code.Should().Be("shop.order.no-lines");
    }

    [Fact]
    public async Task Every_bad_line_is_reported_not_only_the_first()
    {
        var customer = await RegisteredCustomer();

        var reply = await Post("/orders", new
        {
            customerId = customer,
            lines = new[] { new { product = "", quantity = 1 }, new { product = "Green tea", quantity = 0 } },
        });

        reply.Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        reply.Errors.Select(error => error.Code)
            .Should().Equal("shop.order-line.no-product", "shop.order-line.quantity-not-positive");
        reply.Errors.Should().OnlyContain(error => error.Field == "lines");
        reply.Errors[1].Details.GetProperty("quantity").GetInt32().Should().Be(0);
    }

    // ── Cancelling an order ────────────────────────────────────────────────────

    [Fact]
    public async Task An_order_can_be_cancelled_shortly_after_it_was_placed()
    {
        var order = await PlacedOrder();
        _clock.Advance(TimeSpan.FromMinutes(29));

        var reply = await Post($"/orders/{order}/cancel", new { reason = "Changed my mind" });
        var after = await Get($"/orders/{order}");

        reply.Status.Should().Be(HttpStatusCode.NoContent);
        reply.IsEmpty.Should().BeTrue();
        after.Result.GetProperty("isCancelled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_order_cannot_be_cancelled_twice()
    {
        var order = await PlacedOrder();
        await Post($"/orders/{order}/cancel", new { reason = "Changed my mind" });

        var reply = await Post($"/orders/{order}/cancel", new { reason = "Again" });

        reply.Status.Should().Be(HttpStatusCode.Conflict);
        reply.Errors[0].Code.Should().Be("shop.order.already-cancelled");
        reply.Errors[0].Details.GetProperty("orderId").GetGuid().Should().Be(order);
    }

    [Fact]
    public async Task An_order_cannot_be_cancelled_once_the_window_has_closed()
    {
        var order = await PlacedOrder();
        _clock.Advance(TimeSpan.FromMinutes(31));

        var reply = await Post($"/orders/{order}/cancel", new { reason = "Too late" });

        reply.Status.Should().Be(HttpStatusCode.UnprocessableEntity);
        reply.Errors[0].Code.Should().Be("shop.order.cancellation-window-closed");
        reply.Errors[0].Details.GetProperty("closedAt").GetDateTimeOffset().Should().Be(Noon.AddMinutes(30));
    }

    // A cancellation says why: the reason is part of the request, and leaving it out is named like any missing value.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_without_a_reason_names_the_missing_field(bool sendNull)
    {
        var order = await PlacedOrder();

        var reply = await Post($"/orders/{order}/cancel", sendNull ? new { reason = (string?)null } : new { });

        reply.Status.Should().Be(HttpStatusCode.BadRequest);
        reply.Errors.Should().ContainSingle();
        reply.Errors[0].Code.Should().Be("general.value.is-required");
        reply.Errors[0].Field.Should().Be("reason");
    }

    [Fact]
    public async Task Cancelling_an_unknown_order_is_refused()
    {
        var unknown = Guid.NewGuid();

        var reply = await Post($"/orders/{unknown}/cancel", new { reason = "Whatever" });

        reply.Status.Should().Be(HttpStatusCode.NotFound);
        reply.Errors[0].Code.Should().Be("shop.order.not-found");
        reply.Errors[0].Details.GetProperty("orderId").GetGuid().Should().Be(unknown);
    }

    [Fact]
    public async Task Reading_an_unknown_order_is_refused()
    {
        var reply = await Get($"/orders/{Guid.NewGuid()}");

        reply.Status.Should().Be(HttpStatusCode.NotFound);
        reply.Errors[0].Code.Should().Be("shop.order.not-found");
    }

    // ── Every answer ───────────────────────────────────────────────────────────

    // A success is the result itself, the same bytes every time: no envelope, no time, no correlation id in the body.
    [Fact]
    public async Task A_success_is_the_result_itself()
    {
        var order = await PlacedOrder();

        var first = await _http.GetStringAsync($"/orders/{order}");
        var second = await _http.GetStringAsync($"/orders/{order}");

        var body = JsonDocument.Parse(first).RootElement;
        body.GetProperty("id").GetGuid().Should().Be(order);
        body.TryGetProperty("success", out _).Should().BeFalse();
        body.TryGetProperty("result", out _).Should().BeFalse();
        second.Should().Be(first);
    }

    [Fact]
    public async Task Every_refusal_carries_the_time_and_the_correlation_id_of_the_request()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/customers") { Content = JsonContent.Create(new { email = "" }) };
        request.Headers.Add("X-Correlation-Id", "trace-42");

        var reply = await Reply.From(await _http.SendAsync(request));

        reply.Body.GetProperty("timestamp").GetDateTimeOffset().Should().Be(Noon);
        reply.Body.GetProperty("correlationId").GetString().Should().Be("trace-42");
    }

    // The documentation shows this very answer: Replies/late-cancellation.json is copied into it.
    [Fact]
    public async Task A_refusal_reaches_the_client_exactly_as_documented()
    {
        var order = await PlacedOrder();
        _clock.Advance(TimeSpan.FromMinutes(31));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orders/{order}/cancel") { Content = JsonContent.Create(new { reason = "Too late" }) };
        request.Headers.Add("X-Correlation-Id", "trace-42");

        var response = await _http.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var documented = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Replies", "late-cancellation.json"));
        var actual = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        JsonNode.DeepEquals(actual, JsonNode.Parse(documented)).Should().BeTrue(
            "the documented answer must be the real one, but the shop answered:\n{0}", actual);
    }

    // ── Finding orders ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Orders_are_found_page_by_page_the_newest_first()
    {
        var customer = await RegisteredCustomer();
        var order = new { customerId = customer, lines = new[] { new { product = "Green tea", quantity = 1 } } };
        var first = (await Post("/orders", order)).Result.GetGuid();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = (await Post("/orders", order)).Result.GetGuid();

        var reply = await Get("/orders?page=1&pageSize=1");

        reply.Status.Should().Be(HttpStatusCode.OK);
        reply.Result.GetProperty("items").EnumerateArray().Select(order => order.GetProperty("id").GetGuid()).Should().Equal(second);
        reply.Result.GetProperty("totalCount").GetInt32().Should().Be(2);
        (await Get("/orders?page=2&pageSize=1")).Result.GetProperty("items")[0].GetProperty("id").GetGuid().Should().Be(first);
    }

    // The query string of a GET is bound like a body: a value the query needs and left out is named as missing.
    // The paging rules are the request's own, a validator's.
    [Theory]
    [InlineData("/orders?page=0&pageSize=20", "page", "validation.greater-than-or-equal.failed")]
    [InlineData("/orders?pageSize=20", "page", "general.value.is-required")]
    [InlineData("/orders?page=1", "pageSize", "general.value.is-required")]
    [InlineData("/orders?page=1&pageSize=0", "pageSize", "validation.inclusive-between.failed")]
    [InlineData("/orders?page=1&pageSize=101", "pageSize", "validation.inclusive-between.failed")]
    public async Task A_page_out_of_range_names_the_parameter(string path, string field, string code)
    {
        var reply = await Get(path);

        reply.Status.Should().Be(HttpStatusCode.BadRequest);
        reply.Errors.Should().ContainSingle();
        reply.Errors[0].Field.Should().Be(field);
        reply.Errors[0].Code.Should().Be(code);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private async Task<Guid> RegisteredCustomer() =>
        (await Post("/customers", new { email = "ann@example.com" })).Result.GetGuid();

    private async Task<Guid> PlacedOrder()
    {
        var customer = await RegisteredCustomer();
        var placed = await Post("/orders", new { customerId = customer, lines = new[] { new { product = "Green tea", quantity = 2 } } });
        return placed.Result.GetGuid();
    }

    private async Task<Reply> Post(string path, object body) =>
        await Reply.From(await _http.PostAsJsonAsync(path, body));

    private async Task<Reply> Get(string path) =>
        await Reply.From(await _http.GetAsync(path));

    // A success is the result itself (204: no body); a refusal is the envelope (ADR-041).
    private sealed record Reply(HttpStatusCode Status, JsonElement Body, bool IsEmpty)
    {
        public bool Succeeded => (int)Status is >= 200 and < 300;

        public bool Success => Body.GetProperty("success").GetBoolean();

        public JsonElement Result => Succeeded
            ? Body
            : throw new InvalidOperationException($"The shop refused with {(int)Status}: {Body}");

        public IReadOnlyList<ReplyError> Errors =>
        [
            .. Body.GetProperty("errors").EnumerateArray().Select(error => new ReplyError(
                error.GetProperty("code").GetString()!,
                error.GetProperty("field").GetString(),
                error.GetProperty("details"))),
        ];

        public static async Task<Reply> From(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(text.Length == 0 ? "null" : text);
            return new Reply(response.StatusCode, document.RootElement.Clone(), text.Length == 0);
        }
    }

    private sealed record ReplyError(string Code, string? Field, JsonElement Details);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

public sealed class Shop_built_with_Koto : ShopBehaviour<Shop.Api.Endpoints.PlaceOrderEndpoint>;

public sealed class Shop_built_without_Koto : ShopBehaviour<Shop.WithoutKoto.EntryPoint>;
