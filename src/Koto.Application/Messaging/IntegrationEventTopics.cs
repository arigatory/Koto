using System.Reflection;

namespace Koto.Application;

/// <summary>
/// The "one type, one topic" convention: every integration contract declares
/// <c>public const string Topic = "service.event-name";</c>. This is the single place that resolves it —
/// used by publishing and subscribing (Koto.Messaging.Wolverine) and by test producers
/// (Koto.Testing.Integration).
/// </summary>
public static class IntegrationEventTopics
{
    /// <summary>The topic of the contract <typeparamref name="T"/>, read from its <c>Topic</c> constant.</summary>
    public static string For<T>()
        where T : IIntegrationEvent => For(typeof(T));

    /// <summary>The topic of a contract, read from its <c>Topic</c> constant.</summary>
    /// <exception cref="InvalidOperationException">The type declares no <c>Topic</c> constant.</exception>
    public static string For(Type eventType)
    {
        var field = eventType.GetField(
            "Topic", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        if (field?.GetRawConstantValue() is not string topic || string.IsNullOrWhiteSpace(topic))
        {
            throw new InvalidOperationException(
                $"Integration event '{eventType.FullName}' must declare " +
                "'public const string Topic = \"service.event-name\";'");
        }

        return topic;
    }
}
