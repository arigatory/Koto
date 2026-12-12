using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Shop.Api.Endpoints;
using Shop.Application.Orders;
using Shop.Domain.Orders;

namespace Shop.Behaviour.Tests;

/// <summary>
/// A command with an outcome over HTTP (owner's decision A1 of round 4), in the shop built with Koto only: every ending
/// of the command commits, the endpoint answers each outcome, and the steps around the command keep a limit by the
/// client's address — a guess taken before the command goes back unless the code was unknown, also when the command throws.
/// </summary>
public sealed class PromoCodeEndpointTests : IDisposable
{
    private readonly WebApplicationFactory<ApplyPromoCodeEndpoint> _app;
    private readonly HttpClient _http;

    public PromoCodeEndpointTests() : this(promoCodes: null)
    {
    }

    private PromoCodeEndpointTests(IPromoCodes? promoCodes)
    {
        _app = new WebApplicationFactory<ApplyPromoCodeEndpoint>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            if (promoCodes is not null) services.AddSingleton(promoCodes);
        }));
        _http = _app.CreateClient();
    }

    public void Dispose()
    {
        _http.Dispose();
        _app.Dispose();
    }

    private PromoCodeGuesses Guesses => _app.Services.GetRequiredService<PromoCodeGuesses>();

    private async Task<Guid> AnOrder()
    {
        var customer = await (await _http.PostAsJsonAsync("/customers", new { email = $"{Guid.NewGuid():N}@example.com" })).Content.ReadFromJsonAsync<Guid>();
        var placed = await _http.PostAsJsonAsync("/orders", new { customerId = customer, lines = new[] { new { product = "Green tea", quantity = 1 } } });
        return await placed.Content.ReadFromJsonAsync<Guid>();
    }

    private Task<HttpResponseMessage> Apply(Guid order, string code) =>
        _http.PostAsJsonAsync($"/orders/{order}/promo-code", new { code });

    private static async Task<JsonElement> FirstError(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("errors")[0];

    // The response is disposed right after the client has it: a guess given back comes a moment later.
    private async Task GuessesTakenAre(int expected)
    {
        for (var tries = 0; tries < 100 && Guesses.TakenBy("unknown") != expected; tries++)
            await Task.Delay(10);
        Guesses.TakenBy("unknown").Should().Be(expected);
    }

    [Fact]
    public async Task A_known_code_answers_the_discount_and_uses_no_guess()
    {
        var order = await AnOrder();

        var response = await Apply(order, "WELCOME10");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"discountPercent":10}""");
        await GuessesTakenAre(0);
    }

    [Fact]
    public async Task An_unknown_code_is_counted_and_answered_404_with_the_attempts_left()
    {
        var order = await AnOrder();

        var response = await Apply(order, "FREE");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var error = await FirstError(response);
        error.GetProperty("code").GetString().Should().Be("shop.promo-code.not-found");
        error.GetProperty("details").GetProperty("attemptsLeft").GetInt32().Should().Be(Order.MaxUnknownPromoCodes - 1);
        await GuessesTakenAre(1);
    }

    [Fact]
    public async Task A_client_that_guessed_too_many_codes_is_refused_before_the_command()
    {
        for (var guess = 0; guess < PromoCodeGuesses.PerMinute; guess++)
            await Apply(await AnOrder(), "FREE");

        var refused = await Apply(await AnOrder(), "WELCOME10");

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await FirstError(refused)).GetProperty("code").GetString().Should().Be("shop.promo-code.rate-limited");
    }

    #region snippet:release-on-exception
    [Fact]
    public async Task A_guess_goes_back_when_the_command_throws()
    {
        using var shop = new PromoCodeEndpointTests(new BrokenPromoCodes());
        var order = await shop.AnOrder();

        var response = await shop.Apply(order, "WELCOME10");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        await shop.GuessesTakenAre(0);
    }

    private sealed class BrokenPromoCodes : IPromoCodes
    {
        public Task<PromoCode?> FindAsync(string code, CancellationToken ct = default) =>
            throw new TimeoutException("The promo code store does not answer.");
    }
    #endregion
}
