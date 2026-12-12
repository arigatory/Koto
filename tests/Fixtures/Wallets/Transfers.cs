using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;

namespace Wallets;

public sealed record WalletNotFound(WalletId Wallet) : Error("wallets.wallet.not-found", "There is no such wallet.");

public sealed record OpenWallet(WalletId Wallet, int Balance) : ICommand;

public sealed class OpenWalletHandler(IRepository<Wallet, WalletId> wallets) : ICommandHandler<OpenWallet>
{
    public Task<AppResult> HandleAsync(OpenWallet command, CancellationToken ct = default)
    {
        wallets.Add(Wallet.Open(command.Wallet, command.Balance));
        return Task.FromResult<AppResult>(Result.Ok);
    }
}

public sealed record SendCoins(TransferId Transfer, WalletId From, WalletId To, int Coins) : ICommand;

public sealed class SendCoinsHandler(IRepository<Wallet, WalletId> wallets, TimeProvider time) : ICommandHandler<SendCoins>
{
    public async Task<AppResult> HandleAsync(SendCoins command, CancellationToken ct = default)
    {
        if (await wallets.GetByIdAsync(command.From, ct) is not { } sender)
            return new WalletNotFound(command.From);
        var coins = Coins.Create(command.Coins);
        if (coins.IsFailure)
            return coins.Errors;

        Probe.Attempts.AddOrUpdate(command.Transfer, 1, (_, n) => n + 1);
        return sender.Send(command.Transfer, command.To, coins.Value, time.GetUtcNow());
    }
}

public sealed record FreezeWallet(WalletId Wallet) : ICommand;

public sealed class FreezeWalletHandler(IRepository<Wallet, WalletId> wallets) : ICommandHandler<FreezeWallet>
{
    public async Task<AppResult> HandleAsync(FreezeWallet command, CancellationToken ct = default)
    {
        if (await wallets.GetByIdAsync(command.Wallet, ct) is not { } wallet)
            return new WalletNotFound(command.Wallet);
        wallet.Freeze();
        return Result.Ok;
    }
}

/// <summary>When coins are sent, the recipient receives them; a refusal of the recipient refuses the transfer.</summary>
public sealed class CreditTheRecipient(IRepository<Wallet, WalletId> wallets, WalletDb db) : IDomainEventHandler<CoinsSent>
{
    public async Task<AppResult> HandleAsync(CoinsSent sent, CancellationToken ct)
    {
        // What a handler sees in a query of its own: the sender's debit, saved in the transaction before the handlers ran.
        Probe.SenderBalanceSeen[sent.TransferId] = await db.Wallets.AsNoTracking()
            .Where(w => w.Id == sent.From).Select(w => w.Balance).SingleAsync(ct);
        if (Probe.Throw.TryRemove(sent.TransferId, out _))
            throw new InvalidOperationException("The handler broke.");

        if (await wallets.GetByIdAsync(sent.To, ct) is not { } recipient)
            return new WalletNotFound(sent.To);
        return recipient.Receive(sent.TransferId, sent.Coins);
    }
}

/// <summary>An integration event from a domain event: it leaves with the commit of the transfer, or not at all.</summary>
public sealed class AnnounceTheTransfer(IIntegrationEventPublisher publisher) : IDomainEventHandler<CoinsReceived>
{
    public async Task<AppResult> HandleAsync(CoinsReceived received, CancellationToken ct)
    {
        await publisher.PublishAsync(new CoinsTransferred
        {
            TransferId = received.TransferId.Value,
            To = received.To.Value,
            Coins = received.Coins.Amount,
            OccurredAt = DateTimeOffset.UnixEpoch,
        }, ct);
        return Result.Ok;
    }
}

public sealed record CoinsTransferred : IntegrationEvent
{
    public const string Topic = "wallets.coins-transferred";

    public Guid TransferId { get; init; }

    public Guid To { get; init; }

    public int Coins { get; init; }
}

/// <summary>What the tests observe and the faults they inject.</summary>
public static class Probe
{
    /// <summary>How many times the handler of each transfer ran (a repeat after a conflict runs it again).</summary>
    public static readonly ConcurrentDictionary<TransferId, int> Attempts = new();

    /// <summary>The sender's balance the recipient's handler read from the database.</summary>
    public static readonly ConcurrentDictionary<TransferId, int> SenderBalanceSeen = new();

    /// <summary>Transfers whose recipient handler throws once.</summary>
    public static readonly ConcurrentDictionary<TransferId, bool> Throw = new();
}
