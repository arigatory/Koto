using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koto.Testing.Tests;

/// <summary>
/// A command that gave up on a key taken in the in-memory store is logged as on PostgreSQL: Warning 1104 says which
/// aggregate was stored already, in the store's words (round 5).
/// </summary>
public sealed class InMemoryDuplicateKeyWarningTests
{
    private sealed record WalletId(Guid Value) : StronglyTypedId<Guid>(Value);

    private sealed class Wallet : AggregateRoot<WalletId>
    {
        private Wallet(WalletId id) : base(id) { }

        public static Wallet Open(Guid id) => new(new WalletId(id));
    }

    private sealed class Wallets(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Wallet, WalletId>(unitOfWork);

    // Adds without looking: only the key stands between two wallets of one id.
    private sealed record OpenWallet(Guid Id) : ICommand;

    private sealed class OpenWalletHandler(IRepository<Wallet, WalletId> wallets) : ICommandHandler<OpenWallet>
    {
        public Task<AppResult> HandleAsync(OpenWallet command, CancellationToken ct = default)
        {
            wallets.Add(Wallet.Open(command.Id));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class Warnings : ILoggerProvider
    {
        public ConcurrentQueue<(int Id, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Warnings owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    owner.Entries.Enqueue((eventId.Id, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public async Task A_duplicate_that_gave_up_says_which_aggregate_was_stored_already()
    {
        var warnings = new Warnings();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(warnings));
        services.AddKotoInMemoryPersistence();
        services.AddScoped<IRepository<Wallet, WalletId>, Wallets>();
        services.AddScoped<ICommandHandler<OpenWallet>, OpenWalletHandler>();
        services.AddKotoApplication(o => o.AddTransactionBehavior(maxAttempts: 2));
        await using var provider = services.BuildServiceProvider();
        var open = new OpenWallet(Guid.NewGuid());
        await using (var first = provider.CreateAsyncScope())
            (await first.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(open)).IsSuccess.Should().BeTrue();

        await using var again = provider.CreateAsyncScope();
        var second = await again.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(open);

        second.FirstError.Code.Should().Be("general.aggregate.already-exists");
        warnings.Entries.Should().ContainSingle(e => e.Id == 1104).Which.Message.Should()
            .StartWith("OpenWallet lost the race 2 times (the same key written by another command: Wallet ")
            .And.Contain(open.Id.ToString())
            .And.Contain("is already stored: an aggregate is added once.) and gave up: it answers general.aggregate.already-exists");
    }
}
