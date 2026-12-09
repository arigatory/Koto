using System.Security.Cryptography;
using System.Text;
using Koto.Application;
using Koto.Domain;
using Wolverine;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// Turns a domain event into the integration event other services hear (ADR-030). Derive, implement
/// <see cref="Translate"/>, and Wolverine finds the class whatever its name (it is an <see cref="IWolverineHandler"/>);
/// the integration event goes out as a cascading message through the outbox.
/// <code>
/// public sealed class OrderPlacedTranslator : DomainEventTranslator&lt;OrderPlaced, OrderPlacedIntegrationEvent&gt;
/// {
///     protected override OrderPlacedIntegrationEvent Translate(OrderPlaced placed) =&gt; new(placed.OrderId.Value);
/// }
/// </code>
/// <para>
/// The integration event's <see cref="IIntegrationEvent.EventId"/> is derived from the domain event's
/// <see cref="IDomainEvent.EventId"/> and the integration event type: when the translator runs again for the same domain
/// event (a retry, a node that died before acknowledging), the second copy carries the same id, and the receiver's
/// deduplication drops it. A random id would make the copy look like a new event. <see cref="IIntegrationEvent.OccurredAt"/>
/// is the domain event's, so both copies are equal.
/// </para>
/// </summary>
/// <typeparam name="TDomainEvent">The domain event raised inside this service.</typeparam>
/// <typeparam name="TIntegrationEvent">The integration event published to other services.</typeparam>
public abstract class DomainEventTranslator<TDomainEvent, TIntegrationEvent> : IWolverineHandler
    where TDomainEvent : IDomainEvent
    where TIntegrationEvent : IntegrationEvent
{
    private static readonly byte[] TypeName = Encoding.UTF8.GetBytes(typeof(TIntegrationEvent).FullName!);

    /// <summary>
    /// Called by Wolverine: translates <paramref name="domainEvent"/>, gives the result its derived id and the domain
    /// event's <see cref="IDomainEvent.OccurredAt"/> (the fact happened then, not when it was translated).
    /// </summary>
    public TIntegrationEvent Handle(TDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var integrationEvent = Translate(domainEvent);
        // `with` on the base record clones the runtime type, so the cast back is safe.
        return (TIntegrationEvent)(integrationEvent with
        {
            EventId = EventIdFor(domainEvent.EventId),
            OccurredAt = domainEvent.OccurredAt,
        });
    }

    /// <summary>
    /// Builds the integration event; its <see cref="IIntegrationEvent.EventId"/> and <see cref="IIntegrationEvent.OccurredAt"/>
    /// are replaced as described on the class.
    /// </summary>
    protected abstract TIntegrationEvent Translate(TDomainEvent domainEvent);

    /// <summary>
    /// The id the integration event gets for the domain event <paramref name="domainEventId"/>: a name-based
    /// (version 5, SHA-1) UUID of the domain event id and the integration event type, the same on every run.
    /// </summary>
    public static Guid EventIdFor(Guid domainEventId)
    {
        Span<byte> input = stackalloc byte[16 + TypeName.Length];
        domainEventId.TryWriteBytes(input[..16], bigEndian: true, out _);
        TypeName.CopyTo(input[16..]);

        Span<byte> hash = stackalloc byte[20];
#pragma warning disable CA5350 // SHA-1 names a UUID (RFC 9562, version 5); it protects nothing.
        SHA1.HashData(input, hash);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }
}
