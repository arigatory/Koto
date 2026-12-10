using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Koto.EventSourcing.Marten.Tests;

// --- Two tills and a journal, all event-sourced: a payment is one commit over three streams (ADR-040 §3.5) ---

public sealed record TillId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record JournalId(Guid Value) : StronglyTypedId<Guid>(Value);

[NoHandler]
public sealed record TillOpened(Guid TillId, int Coins, bool Closed) : DomainEvent;

/// <summary>Coins left the payer; the payee gets them in a handler of this event.</summary>
public sealed record TillPaid(Guid From, Guid To, Guid Journal, int Coins) : DomainEvent;

/// <summary>Coins arrived; a handler writes the payment into the journal.</summary>
public sealed record TillGot(Guid TillId, Guid From, Guid Journal, int Coins) : DomainEvent;

[NoHandler]
public sealed record JournalWritten(Guid JournalId, Guid From, Guid To, int Coins, int PayerBalanceSeen) : DomainEvent;

public sealed record TillClosed(Guid TillId) : Error("tills.till.closed", "The till is closed.");

public sealed record TillNotFound(Guid TillId) : Error("tills.till.not-found", "There is no such till.");

public sealed class Till : EventSourcedAggregateRoot<TillId>
{
    private Till() { }

    public int Balance { get; private set; }

    public bool Closed { get; private set; }

    public static Till Open(int coins, bool closed = false)
    {
        var till = new Till();
        till.RaiseEvent(new TillOpened(Guid.NewGuid(), coins, closed));
        return till;
    }

    public void Pay(TillId to, JournalId journal, int coins) => RaiseEvent(new TillPaid(Id.Value, to.Value, journal.Value, coins));

    public Result Get(Guid from, Guid journal, int coins)
    {
        if (Closed)
            return new TillClosed(Id.Value);
        RaiseEvent(new TillGot(Id.Value, from, journal, coins));
        return Result.Ok;
    }

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case TillOpened opened:
                Id = new TillId(opened.TillId);
                Balance = opened.Coins;
                Closed = opened.Closed;
                break;
            case TillPaid paid:
                Balance -= paid.Coins;
                break;
            case TillGot got:
                Balance += got.Coins;
                break;
        }
    }
}

public sealed class Journal : EventSourcedAggregateRoot<JournalId>
{
    private Journal() { }

    public int Entries { get; private set; }

    public static Journal Write(JournalId id, Guid from, Guid to, int coins, int payerBalanceSeen)
    {
        var journal = new Journal();
        journal.RaiseEvent(new JournalWritten(id.Value, from, to, coins, payerBalanceSeen));
        return journal;
    }

    protected override void Apply(IDomainEvent @event)
    {
        if (@event is JournalWritten written)
        {
            Id = new JournalId(written.JournalId);
            Entries++;
        }
    }
}

public sealed record PayFromTill(TillId From, TillId To, JournalId Journal, int Coins) : ICommand;

public sealed class PayFromTillHandler(IEventSourcedRepository<Till, TillId> tills) : ICommandHandler<PayFromTill>
{
    public async Task<AppResult> HandleAsync(PayFromTill command, CancellationToken ct = default)
    {
        if (await tills.GetByIdAsync(command.From, ct) is not { } payer)
            return new TillNotFound(command.From.Value);
        payer.Pay(command.To, command.Journal, command.Coins);
        tills.Append(payer);
        return AppResult.Ok;
    }
}

/// <summary>The second stream: the payee gets the coins, or refuses and the payment does not happen.</summary>
public sealed class CreditThePayee(IEventSourcedRepository<Till, TillId> tills) : IDomainEventHandler<TillPaid>
{
    public async Task<AppResult> HandleAsync(TillPaid paid, CancellationToken ct)
    {
        if (await tills.GetByIdAsync(new TillId(paid.To), ct) is not { } payee)
            return new TillNotFound(paid.To);
        var got = payee.Get(paid.From, paid.Journal, paid.Coins);
        if (got.IsSuccess)
            tills.Append(payee);
        return got;
    }
}

/// <summary>The third stream, one round later: the journal, with the payer's balance as this handler sees it.</summary>
public sealed class WriteTheJournal(
    IEventSourcedRepository<Till, TillId> tills, IEventSourcedRepository<Journal, JournalId> journals)
    : IDomainEventHandler<TillGot>
{
    public static readonly ConcurrentDictionary<Guid, int> PayerBalanceSeen = new();

    public async Task<AppResult> HandleAsync(TillGot got, CancellationToken ct)
    {
        var payer = (await tills.GetByIdAsync(new TillId(got.From), ct))!;
        PayerBalanceSeen[got.Journal] = payer.Balance;
        journals.Append(Journal.Write(new JournalId(got.Journal), got.From, got.TillId, got.Coins, payer.Balance));
        return AppResult.Ok;
    }
}

/// <summary>
/// ADR-040 §3.5 on Marten: the handlers of the events of event-sourced aggregates run inside
/// <see cref="MartenUnitOfWork.CommitAsync"/>, append to other streams in the same commit, see the staged aggregates
/// through the repository, and a refusal rolls every stream back.
/// </summary>
public sealed class DomainEventsInTheCommitTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKotoMartenWithoutOutbox(_postgres.GetConnectionString());
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<PayFromTill>, PayFromTillHandler>();
        services.AddTransient<IDomainEventHandler<TillPaid>, CreditThePayee>();
        services.AddTransient<IDomainEventHandler<TillGot>, WriteTheJournal>();
        _provider = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    private async Task<TillId> OpenAsync(int coins, bool closed = false)
    {
        var till = Till.Open(coins, closed);
        await using var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().Append(till);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return till.Id;
    }

    private async Task<AppResult> SendAsync(ICommand command)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    private async Task<int?> BalanceAsync(TillId id)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().GetByIdAsync(id))?.Balance;
    }

    private async Task<Journal?> JournalAsync(JournalId id)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Journal, JournalId>>().GetByIdAsync(id);
    }

    [Fact]
    public async Task A_payment_cascades_through_three_streams_in_one_commit()
    {
        var (from, to) = (await OpenAsync(10), await OpenAsync(0));
        var journal = new JournalId(Guid.NewGuid());

        var result = await SendAsync(new PayFromTill(from, to, journal, 4));

        result.IsSuccess.Should().BeTrue();
        (await BalanceAsync(from)).Should().Be(6);
        (await BalanceAsync(to)).Should().Be(4);
        (await JournalAsync(journal))!.Entries.Should().Be(1);
    }

    [Fact]
    public async Task A_handler_sees_the_staged_aggregate_through_the_repository()
    {
        var (from, to) = (await OpenAsync(10), await OpenAsync(0));
        var journal = new JournalId(Guid.NewGuid());

        (await SendAsync(new PayFromTill(from, to, journal, 3))).IsSuccess.Should().BeTrue();

        WriteTheJournal.PayerBalanceSeen[journal.Value].Should().Be(7, "the payer's debit is staged, not yet stored");
    }

    [Fact]
    public async Task A_refusal_rolls_every_stream_back_and_answers_the_command()
    {
        var (from, to) = (await OpenAsync(10), await OpenAsync(0, closed: true));
        var journal = new JournalId(Guid.NewGuid());

        var result = await SendAsync(new PayFromTill(from, to, journal, 4));

        result.FirstError.Code.Should().Be("tills.till.closed");
        (await BalanceAsync(from)).Should().Be(10);
        (await BalanceAsync(to)).Should().Be(0);
        (await JournalAsync(journal)).Should().BeNull();
    }

    [Fact]
    public async Task A_direct_commit_outside_a_command_runs_the_handlers_too()
    {
        var (from, to) = (await OpenAsync(10), await OpenAsync(0));
        var journal = new JournalId(Guid.NewGuid());

        await using (var scope = _provider.CreateAsyncScope())
        {
            var tills = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>();
            var payer = (await tills.GetByIdAsync(from))!;
            payer.Pay(to, journal, 2);
            tills.Append(payer);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        (await BalanceAsync(to)).Should().Be(2);
        (await JournalAsync(journal)).Should().NotBeNull();
    }
}
