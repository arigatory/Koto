using Koto.Domain;
using Bonus.Application.Accounts;
using Bonus.Domain.Accounts;
using Bonus.Domain.Transfers;

namespace Bonus.Application.Transfers;

using Koto.Application;

#region snippet:transfer-command
public sealed record TransferPointsCommand(Guid TransferId, Guid From, Guid To, int Points) : ICommand;

public sealed class TransferPointsHandler(IAccountRepository accounts, ITransferRepository transfers, TimeProvider clock)
    : ICommandHandler<TransferPointsCommand>
{
    public async Task<AppResult> HandleAsync(TransferPointsCommand command, CancellationToken ct = default)
    {
        var (from, to) = (new AccountId(command.From), new AccountId(command.To));
        await accounts.LockAsync([from, to], ct);   // first: a copy of this command waits here, then finds the transfer

        var id = new TransferId(command.TransferId);
        if (await transfers.GetByIdAsync(id, ct) is { } earlier) return earlier.AcceptRepeat(from, to, command.Points);

        var points = Points.Create(command.Points);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.Points));

        var made = Transfer.Make(id, from, to, points.Value, clock.GetUtcNow());
        if (made.IsFailure) return made.Errors;

        transfers.Add(made.Value);
        return AppResult.Ok;
    }
}
#endregion

#region snippet:transfer-handlers
/// <summary>The sender gives the points: refused when frozen or short of points, and so is the transfer.</summary>
public sealed class DebitTheSender(IAccountRepository accounts) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        var sender = await accounts.GetByIdAsync(made.From, ct);
        if (sender is null) return new AccountNotFound(made.From.Value);

        return sender.Send(made.Points);
    }
}

/// <summary>The recipient takes the points: refused when frozen, and so is the transfer.</summary>
public sealed class CreditTheRecipient(IAccountRepository accounts) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        var recipient = await accounts.GetByIdAsync(made.To, ct);
        if (recipient is null) return new AccountNotFound(made.To.Value);

        return recipient.Receive(made.Points);
    }
}
#endregion

public sealed class AnnounceTheTransfer(IIntegrationEventPublisher publisher) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        await publisher.PublishAsync(new Contracts.PointsTransferred
        {
            TransferId = made.TransferId.Value,
            From = made.From.Value,
            To = made.To.Value,
            Points = made.Points.Count,
            OccurredAt = made.MadeAt,
        }, ct);
        return AppResult.Ok;
    }
}
