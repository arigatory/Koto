using Koto.Domain;

namespace Bonus.Domain.Notices;

public sealed record TransferNoticeId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static TransferNoticeId New() => new(Guid.NewGuid());
}

/// <summary>What the subscriber heard about a transfer: one notice per message it handled.</summary>
public sealed class TransferNotice : AggregateRoot<TransferNoticeId>
{
    private TransferNotice(TransferNoticeId id, Guid transferId, Guid eventId, DateTimeOffset heardAt) : base(id)
    {
        TransferId = transferId;
        EventId = eventId;
        HeardAt = heardAt;
    }

    private TransferNotice() { }

    public Guid TransferId { get; private set; }
    public Guid EventId { get; private set; }
    public DateTimeOffset HeardAt { get; private set; }

    public static TransferNotice Hear(Guid transferId, Guid eventId, DateTimeOffset now) =>
        new(TransferNoticeId.New(), transferId, eventId, heardAt: now);
}
