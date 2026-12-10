using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Runtime;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Tests;

public sealed record BonusAccountId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record BonusPointsTooFew(int Amount) : Error("bonus.points.negative", "Points cannot be negative.");

/// <summary>A value object written by the skill's recipe: a private constructor, the factory parses.</summary>
public sealed record BonusPoints
{
    private BonusPoints(int amount) => Amount = amount;

    public int Amount { get; }

    public bool IsZero => Amount == 0;

    public static Result<BonusPoints> Create(int amount) =>
        amount < 0 ? new BonusPointsTooFew(amount) : new BonusPoints(amount);
}

/// <summary>The same with a private init and a private parameterless constructor (an EF Core-friendly variant).</summary>
public sealed record BonusNote
{
    private BonusNote()
    {
    }

    public string Text { get; private init; } = "";

    public static BonusNote Of(string text) => new() { Text = text };
}

public sealed record BonusPointsSent(BonusAccountId From, BonusAccountId To, BonusPoints Points, BonusNote Note, DateTimeOffset SentAt)
    : DomainEvent;

/// <summary>
/// Re-review reprobe-b N2: a domain event with a value object (private constructor, a factory) did not deserialize from
/// the durable queue — after a restart all 90 recovered envelopes went to the dead letter queue.
/// </summary>
public class DomainEventSerializationTests
{
    [Fact]
    public async Task A_domain_event_with_value_objects_survives_the_message_serializer()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.UseKotoInProcessMessaging();
            })
            .ConfigureServices(services => services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true))
            .StartAsync();
        var serializer = host.Services.GetRequiredService<IWolverineRuntime>().Options.DefaultSerializer!;
        var sent = new BonusPointsSent(
            new BonusAccountId(Guid.NewGuid()), new BonusAccountId(Guid.NewGuid()),
            BonusPoints.Create(18).Value, BonusNote.Of("thanks"), DateTimeOffset.UnixEpoch);

        var data = serializer.Write(new Envelope(sent));
        var read = serializer.ReadFromData(typeof(BonusPointsSent), new Envelope { Data = data });

        read.Should().Be(sent);
        await host.StopAsync();
    }
}
