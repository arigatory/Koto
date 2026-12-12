# Koto.Testing.Integration

Building blocks for integration tests of Koto microservices (WebApplicationFactory + Testcontainers style). `WebApplicationFactory` runs the host in `Development`, so a Marten service under test creates its schema itself; outside `Development` `AddKotoMarten` only checks it (see the Koto.EventSourcing.Marten README). Extracted from real service suites by the rule of three: test auth, async-effect assertions, parallel commands, and a convention-driven Kafka test producer kept getting copy-pasted between test projects. One more piece builds the code of every Wolverine handler while the test host starts.

## Header test authentication

Replaces the host's real authentication (JWKS, JWT) with a scheme driven by request headers `X-Test-UserId` / `X-Test-Role`:

```csharp
Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
{
    builder.ConfigureServices(services => services.AddHeaderTestAuthentication());
});

using var client = Factory.CreateClient().WithTestUser(userId);          // participant
using var admin  = Factory.CreateClient().WithTestUser(adminId, "Admin"); // role check
```

## Eventually

Polling assertion for asynchronous effects (Kafka consumers, projections, sagas). The description lands in the timeout message:

```csharp
await Eventually.AssertAsync(async () =>
{
    var detail = await client.GetFromJsonAsync<JsonElement>($"/meetups/{id}");
    return detail.GetProperty("status").GetString() == "Settled";
}, TimeSpan.FromSeconds(45), "meetup becomes Settled");
```

## Concurrently

Sends many commands at once, each in its own scope, the way parallel requests or replicas arrive. An invariant under
load is one call and one assertion:

```csharp
var results = await Concurrently.SendAsync(app.Services, 10, _ => new Withdraw(accountId, 7));

(await BalanceOf(accountId)).Should().Be(3);              // never below zero
results.Count(r => r.IsSuccess).Should().Be(1);
```

## Wolverine handlers built at start

Wolverine generates the code of a handler on its first message. A dependency it cannot generate code for (a service
the container builds with a factory) then fails that message, and the message ends in the dead letter queue. In the
test host, build every handler while the host starts, so the test fails there:

```csharp
builder.ConfigureServices(services => services
    .AddHeaderTestAuthentication()
    .CompileWolverineHandlersOnStart());
```

The host does not start, and the exception names each handler and Wolverine's reason. The order of the registrations
does not matter.

## A refusal over HTTP

Names a refusal by its error type, the way `BeFailureWith<T>()` names a handler's: the response is not a success and the
first error of its envelope has the code of `T`. `Which` is that error as JSON. `ErrorCatalog.ShouldBeCovered` (Koto.Testing)
counts it, so an error only an endpoint answers — a limit in `CheckAsync`, the answer to an outcome — lives in the domain
with the others and is covered by its HTTP test:

```csharp
var response = await http.PostAsJsonAsync($"/orders/{order}/promo-code", new { code = "FREE" });

response.StatusCode.Should().Be(HttpStatusCode.NotFound);
response.Should().BeRefusalWith<PromoCodeNotFound>()
    .Which.GetProperty("details").GetProperty("attemptsLeft").GetInt32().Should().Be(2);
```

## RawJsonKafkaProducer

Publishes plain web-cased JSON — exactly what `PublishIntegrationEvents` (Koto.Messaging.Wolverine) produces — so a test can simulate an upstream service or a redelivery. The topic comes from the contract's `public const string Topic` (shared convention via `IntegrationEventTopics` in Koto.Application):

```csharp
using var kafka = new RawJsonKafkaProducer(kafkaContainer.GetBootstrapAddress());
await kafka.PublishAsync(new UserRegisteredV1(userId, null, "Ivan", ["ru"]));   // topic resolved from the type
await kafka.PublishAsync("explicit.topic", payload);                            // or explicit
```

No Testcontainers dependency: container lifecycle stays in your fixture — these pieces compose with any host/container layout (single service, multi-service saga, in-memory TestServer).

## An empty queue

Wolverine keeps a handled message in `wolverine_incoming_envelopes` for 5 minutes with `status = 'Handled'`: the queue is
empty when no row has `status <> 'Handled'`.
