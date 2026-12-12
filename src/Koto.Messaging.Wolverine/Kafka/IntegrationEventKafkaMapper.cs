using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Wolverine;
using Wolverine.Kafka;

namespace Koto.Messaging.Wolverine.Kafka;

/// <summary>
/// Kafka mapping of integration events: the body is plain JSON of the contract (no Wolverine envelope — any stack can
/// read the topic), the record key is <see cref="Envelope.PartitionKey"/> (<c>IIntegrationEvent.PartitionKey</c>), and
/// three headers carry what is needed to follow the event across services: <c>correlation-id</c>,
/// <c>traceparent</c> (W3C) and <c>event-type</c>. On the way in the headers become the envelope's correlation id and
/// trace parent, so the consumer's span continues the producer's trace.
/// </summary>
internal sealed class IntegrationEventKafkaMapper(KafkaTopic topic) : IKafkaEnvelopeMapper
{
    public const string CorrelationIdHeader = "correlation-id";
    public const string TraceParentHeader = "traceparent";
    public const string EventTypeHeader = "event-type";

    private const string MessageTypeHeader = "message-type";

    // Mapped above, or reserved by Wolverine's envelope serializer (EnvelopeSerializer.ReservedHeaderKeys is internal):
    // a foreign producer's header with such a name must not overwrite envelope fields in the durable inbox.
    private static readonly HashSet<string> _notCopied =
    [
        CorrelationIdHeader, TraceParentHeader, EventTypeHeader,
        "source", "message-type", "reply-uri", "content-type", "saga-id", "conversation-id", "destination",
        "accepted-content-types", "id", "parent-id", "group-id", "deduplication-id", "reply-requested", "ack-requested",
        "is-response", "time-to-send", "keep-until", "attempts", "deliver-by", "tenant-id", "topic-name", "user-name",
        "partition-key",
    ];

    public void MapEnvelopeToOutgoing(Envelope envelope, Message<string, byte[]> outgoing)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(outgoing);

        outgoing.Key = string.IsNullOrEmpty(envelope.PartitionKey) ? null! : envelope.PartitionKey;
        outgoing.Headers ??= [];

        // Wolverine checks its endpoints with pings; they are not events.
        if (envelope.MessageType == Envelope.PingMessageType)
        {
            outgoing.Headers.Add(MessageTypeHeader, Encoding.UTF8.GetBytes(Envelope.PingMessageType));
            outgoing.Value = envelope.Data ?? [];
            return;
        }

        outgoing.Value = envelope.Data is { Length: > 0 } data
            ? data
            : throw new InvalidOperationException($"Envelope {envelope.Id} has no serialized body");

        Add(outgoing.Headers, CorrelationIdHeader, envelope.CorrelationId);
        Add(outgoing.Headers, TraceParentHeader, envelope.ParentId);
        Add(outgoing.Headers, EventTypeHeader, envelope.Message?.GetType().FullName ?? topic.MessageType?.FullName);
    }

    public void MapIncomingToEnvelope(Envelope envelope, Message<string, byte[]> incoming)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(incoming);

        envelope.Data = incoming.Value;
        if (Read(incoming, MessageTypeHeader) == Envelope.PingMessageType)
        {
            envelope.MessageType = Envelope.PingMessageType;
            return;
        }

        envelope.MessageType = topic.MessageType is { } type ? global::Wolverine.Util.WolverineMessageNaming.ToMessageTypeName(type) : null;
        if (topic.DefaultSerializer is { } serializer)
        {
            envelope.Serializer = serializer;
            envelope.ContentType = serializer.ContentType;
        }

        if (incoming.Timestamp.Type != TimestampType.NotAvailable)
            envelope.SentAt = incoming.Timestamp.UtcDateTime;
        if (!string.IsNullOrEmpty(incoming.Key))
            envelope.PartitionKey = incoming.Key;

        envelope.CorrelationId = Read(incoming, CorrelationIdHeader);
        if (Read(incoming, TraceParentHeader) is { } traceParent && ActivityContext.TryParse(traceParent, null, out _))
            envelope.ParentId = traceParent;

        foreach (var header in incoming.Headers ?? [])
        {
            if (!_notCopied.Contains(header.Key) && header.GetValueBytes() is { } bytes)
                envelope.Headers.TryAdd(header.Key, Encoding.UTF8.GetString(bytes));
        }
    }

    private static void Add(Headers headers, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            headers.Add(key, Encoding.UTF8.GetBytes(value));
    }

    private static string? Read(Message<string, byte[]> incoming, string key) =>
        incoming.Headers is not null && incoming.Headers.TryGetLastBytes(key, out var bytes) && bytes is not null
            ? Encoding.UTF8.GetString(bytes)
            : null;
}
