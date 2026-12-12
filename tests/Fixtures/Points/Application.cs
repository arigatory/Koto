using Koto.Application;
using Koto.Domain;
using Points.Domain;

namespace Points.Application;

public interface IAccounts : IRepository<Account, AccountId>;

public interface ILedgers : IRepository<Ledger, AccountId>;

public sealed record PointsTransferredV1(Guid From, Guid To, int Points) : IntegrationEvent;

/// <summary>Moves points between two accounts.</summary>
public sealed record SendPointsCommand(Guid From, Guid To, int Points) : ICommand;

public sealed class SendPointsHandler(IAccounts accounts) : ICommandHandler<SendPointsCommand>
{
    public async Task<AppResult> HandleAsync(SendPointsCommand command, CancellationToken ct = default)
    {
        var sender = await accounts.GetByIdAsync(new AccountId(command.From), ct);
        if (sender is null) return new AccountNotFound(command.From);
        return sender.Send(new AccountId(command.To), command.Points, new TransferLimit(TransferLimit.UsualPerDay, SentToday: 0));
    }
}

// The recipient's refusal is the transfer's refusal.
public sealed class CreditTheRecipient(IAccounts accounts) : IDomainEventHandler<PointsSent>
{
    public async Task<AppResult> HandleAsync(PointsSent sent, CancellationToken ct)
    {
        var recipient = await accounts.GetByIdAsync(sent.To, ct);
        if (recipient is null) return new AccountNotFound(sent.To.Value);
        return recipient.Receive(sent.Points);
    }
}

public sealed class AnnounceTheTransfer(IIntegrationEventPublisher publisher, TimeProvider clock) : IDomainEventHandler<PointsSent>
{
    public async Task<AppResult> HandleAsync(PointsSent sent, CancellationToken ct)
    {
        await publisher.PublishAsync(new PointsTransferredV1(sent.From.Value, sent.To.Value, sent.Points) { OccurredAt = clock.GetUtcNow() }, ct);
        return AppResult.Ok;
    }
}

public sealed class RecordTheReceipt(ILedgers ledgers) : IDomainEventHandler<PointsReceived>
{
    public async Task<AppResult> HandleAsync(PointsReceived received, CancellationToken ct)
    {
        var ledger = await ledgers.GetByIdAsync(received.Account, ct);
        ledger?.Record(received.Points);
        return Result.Ok;
    }
}

// A loop on purpose: a receipt tops the account up, which is a receipt again. The commit stops it; the map shows it.
public sealed class TopUpOnReceipt(IAccounts accounts) : IDomainEventHandler<ReceiptRecorded>
{
    public async Task<AppResult> HandleAsync(ReceiptRecorded recorded, CancellationToken ct)
    {
        var account = await accounts.GetByIdAsync(recorded.Account, ct);
        if (account is null) return Result.Ok;
        return account.Receive(1);
    }
}

// A handler of the base type: Koto calls the handlers of an event's own type only, so this one never runs (review4-core
// Н4-1), and the map must not show it at any event.
public sealed class AuditEveryEvent : IDomainEventHandler<DomainEvent>
{
    public Task<AppResult> HandleAsync(DomainEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}
