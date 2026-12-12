using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

// --- A small bank: one invariant per aggregate, the kind that parallel requests break ---

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static AccountId New() => new(Guid.NewGuid());
}

public sealed record NotEnoughMoney(int Balance, int Amount)
    : Error("bank.account.not-enough-money", "The balance does not cover the amount.");

/// <summary>Owned value in the account's own table: its change alone must also be checked.</summary>
public sealed record Holder(string Name);

public sealed class Account : AggregateRoot<AccountId>
{
    private Account() { }

    public Account(AccountId id, int balance) : base(id)
    {
        Balance = balance;
        Holder = new Holder("nobody");
    }

    public int Balance { get; private set; }

    public Holder Holder { get; private set; } = null!;

    public Result Withdraw(int amount)
    {
        if (amount > Balance)
            return new NotEnoughMoney(Balance, amount);

        Balance -= amount;
        return Result.Ok;
    }

    public void Rename(string name) => Holder = new Holder(name);

    public void Deposit(int amount) => Balance += amount;
}

public sealed record BasketId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static BasketId New() => new(Guid.NewGuid());
}

public sealed record BasketIsFull(int Limit) : Error("bank.basket.is-full", "The basket is full.");

public sealed class BasketLine : Entity<Guid>
{
    private BasketLine() { }

    public BasketLine(string product) : base(Guid.NewGuid()) => Product = product;

    public string Product { get; private set; } = string.Empty;
}

/// <summary>Its invariant lives in a child collection: adding a line does not touch the basket's own row.</summary>
public sealed class Basket : AggregateRoot<BasketId>
{
    public const int Limit = 1;

    private readonly List<BasketLine> _lines = [];

    private Basket() { }

    public Basket(BasketId id) : base(id) => Owner = "nobody";

    public string Owner { get; private set; } = string.Empty;

    public IReadOnlyList<BasketLine> Lines => _lines;

    public Result Add(string product)
    {
        if (_lines.Count >= Limit)
            return new BasketIsFull(Limit);

        _lines.Add(new BasketLine(product));
        return Result.Ok;
    }
}

public sealed record NoteId(Guid Value) : StronglyTypedId<Guid>(Value);

/// <summary>Opted out: the last writer wins, on purpose.</summary>
public sealed class Note : AggregateRoot<NoteId>
{
    private Note() { }

    public Note(NoteId id, string text) : base(id) => Text = text;

    public string Text { get; private set; } = string.Empty;

    public void Write(string text) => Text = text;
}

public sealed class BankDb(DbContextOptions<BankDb> options) : KotoDbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Basket> Baskets => Set<Basket>();

    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(b =>
        {
            b.HasKey(a => a.Id);
            b.OwnsOne(a => a.Holder);
        });

        modelBuilder.Entity<Basket>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasMany(x => x.Lines).WithOne().HasForeignKey("BasketId");
            b.Navigation(x => x.Lines).AutoInclude();
        });
        modelBuilder.Entity<BasketLine>(b =>
        {
            b.HasKey(l => l.Id);
            b.Property(l => l.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<Note>(b =>
        {
            b.HasKey(n => n.Id);
            b.HasNoConcurrencyCheck();
        });
    }
}

// --- Commands, written the way a Koto service writes them ---

public sealed record OpenAccount(AccountId Id, int Balance) : ICommand;

public sealed class OpenAccountHandler(IRepository<Account, AccountId> accounts) : ICommandHandler<OpenAccount>
{
    // No "does it exist?" check on purpose: the unique key answers.
    public Task<AppResult> HandleAsync(OpenAccount command, CancellationToken ct = default)
    {
        accounts.Add(new Account(command.Id, command.Balance));
        return Task.FromResult(AppResult.Ok);
    }
}

public sealed record WithdrawMoney(AccountId Id, int Amount) : ICommand;

public sealed class WithdrawMoneyHandler(IRepository<Account, AccountId> accounts) : ICommandHandler<WithdrawMoney>
{
    public async Task<AppResult> HandleAsync(WithdrawMoney command, CancellationToken ct = default)
    {
        var account = await accounts.GetByIdAsync(command.Id, ct);
        if (account is null)
            return new AccountNotFound(command.Id.Value);

        return account.Withdraw(command.Amount);
    }
}

public sealed record AddToBasket(BasketId Id, string Product) : ICommand;

public sealed class AddToBasketHandler(IRepository<Basket, BasketId> baskets) : ICommandHandler<AddToBasket>
{
    public async Task<AppResult> HandleAsync(AddToBasket command, CancellationToken ct = default)
    {
        var basket = await baskets.GetByIdAsync(command.Id, ct);
        if (basket is null)
            return new BasketNotFound(command.Id.Value);

        return basket.Add(command.Product);
    }
}

public sealed record AccountNotFound(Guid AccountId) : Error("bank.account.not-found", "The account does not exist.");

public sealed record BasketNotFound(Guid BasketId) : Error("bank.basket.not-found", "The basket does not exist.");
