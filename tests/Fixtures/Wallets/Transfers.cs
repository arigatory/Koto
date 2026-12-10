using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine;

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

        var sent = sender.Send(command.Transfer, command.To, coins.Value, time.GetUtcNow());
        if (sent.IsSuccess)
            Probe.Raised[command.Transfer] = sender.DomainEvents.OfType<CoinsSent>().Last();
        return sent;
    }
}

public sealed record ReceiveCoins(TransferId Transfer, WalletId To, Coins Coins) : ICommand;

public sealed class ReceiveCoinsHandler(IRepository<Wallet, WalletId> wallets) : ICommandHandler<ReceiveCoins>
{
    public async Task<AppResult> HandleAsync(ReceiveCoins command, CancellationToken ct = default)
    {
        if (await wallets.GetByIdAsync(command.To, ct) is not { } recipient)
            return new WalletNotFound(command.To);

        var received = recipient.Receive(command.Coins);
        if (received.IsSuccess && Probe.CrashOnce.TryRemove(command.Transfer, out _))
            throw new InvalidOperationException("The process died before the commit.");
        return received;
    }
}

public sealed record ReturnCoins(TransferId Transfer, WalletId To, Coins Coins) : ICommand;

public sealed class ReturnCoinsHandler(IRepository<Wallet, WalletId> wallets) : ICommandHandler<ReturnCoins>
{
    public async Task<AppResult> HandleAsync(ReturnCoins command, CancellationToken ct = default)
    {
        if (await wallets.GetByIdAsync(command.To, ct) is not { } sender)
            return new WalletNotFound(command.To);

        sender.TakeBack(command.Coins);
        Probe.Returned[command.Transfer] = true;
        return Result.Ok;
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

/// <summary>When coins are sent, the recipient receives them; when the recipient refuses, the sender takes them back.</summary>
public sealed class CreditTheRecipient : DomainEventHandler<CoinsSent>
{
    protected override ICommand Then(CoinsSent sent) => new ReceiveCoins(sent.TransferId, sent.To, sent.Coins);

    protected override ICommand? IfRefused(CoinsSent sent, IReadOnlyList<EnrichedError> errors) =>
        new ReturnCoins(sent.TransferId, sent.From, sent.Coins);
}

/// <summary>What the tests observe and the faults they inject.</summary>
public static class Probe
{
    /// <summary>The CoinsSent each committed transfer raised (the last attempt wins: it is the one that committed).</summary>
    public static readonly ConcurrentDictionary<TransferId, CoinsSent> Raised = new();

    /// <summary>Transfers whose coins came back.</summary>
    public static readonly ConcurrentDictionary<TransferId, bool> Returned = new();

    /// <summary>Transfers whose first receive dies before its commit.</summary>
    public static readonly ConcurrentDictionary<TransferId, bool> CrashOnce = new();
}
