using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Shop.Api.Endpoints;
using Shop.Application.Customers;

namespace Shop.Tests;

/// <summary>
/// A read model over HTTP: the GET is one read of a row kept ready, its answer names its version (<c>ETag</c>), and a
/// client that already has that version gets <c>304 Not Modified</c> without the body.
/// </summary>
public sealed class CustomerOrdersEndpointTests : IDisposable
{
    private readonly WebApplicationFactory<GetCustomerOrdersEndpoint> _app = new();
    private readonly HttpClient _http;

    public CustomerOrdersEndpointTests() => _http = _app.CreateClient();

    public void Dispose()
    {
        _http.Dispose();
        _app.Dispose();
    }

    #region snippet:conditional-get-test
    [Fact]
    public async Task A_client_that_has_the_answer_is_not_sent_it_again_until_it_changes()
    {
        var ann = await (await _http.PostAsJsonAsync("/customers", new { email = $"{Guid.NewGuid():N}@example.com" })).Content.ReadFromJsonAsync<Guid>();

        var first = await _http.GetAsync($"/customers/{ann}/orders");
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.Content.ReadFromJsonAsync<CustomerOrders>())!.Placed.Should().Be(0);

        // The client sends the tag it has: nothing changed, so there is no body to send.
        var again = await Get($"/customers/{ann}/orders", ifNoneMatch: first.Headers.ETag!.ToString());
        again.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await again.Content.ReadAsByteArrayAsync()).Should().BeEmpty();

        // An order is placed: the read model is refreshed in its transaction, and the same tag now gets the new answer.
        (await _http.PostAsJsonAsync("/orders", new { customerId = ann, lines = new[] { new { product = "Green tea", quantity = 1 } } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var changed = await Get($"/customers/{ann}/orders", ifNoneMatch: first.Headers.ETag.ToString());
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await changed.Content.ReadFromJsonAsync<CustomerOrders>())!.Placed.Should().Be(1);
        changed.Headers.ETag.Should().NotBe(first.Headers.ETag);
    }
    #endregion

    private Task<HttpResponseMessage> Get(string uri, string ifNoneMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return _http.SendAsync(request);
    }
}
