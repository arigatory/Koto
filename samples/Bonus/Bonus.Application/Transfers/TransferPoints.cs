using Koto.Domain;
using Bonus.Application.Accounts;
using Bonus.Domain.Accounts;
using Bonus.Domain.Transfers;

namespace Bonus.Application.Transfers;

using Koto.Application;

public sealed record TransferPointsCommand(Guid TransferId, Guid From, Guid To, int Points) : ICommand;

public sealed record TransferAlreadyMade(Guid TransferId)
    : Error("bonus.transfer.already-made", "This transfer has already been made.");

public sealed class TransferPointsHandler(IAccountRepository accounts, ITransferRepository transfers, TimeProvider clock)
    : ICommandHandler<TransferPointsCommand>
{
    public async Task<AppResult> HandleAsync(TransferPointsCommand command, CancellationToken ct = default)
    {
        await accounts.LockAsync([new AccountId(command.From), new AccountId(command.To)], ct);

        var id = new TransferId(command.TransferId);
        if (await transfers.GetByIdAsync(id, ct) is not null) return new TransferAlreadyMade(command.TransferId);

        var points = Points.Create(command.Points);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.Points));

        var made = Transfer.Make(id, new AccountId(command.From), new AccountId(command.To), points.Value, clock.GetUtcNow());
        if (made.IsFailure) return made.Errors;

        transfers.Add(made.Value);
        return AppResult.Ok;
    }
}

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
