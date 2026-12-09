using System.Data;
using AwesomeAssertions;
using Koto.Application;
using Koto.Testing.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var db = new BankDb(new DbContextOptionsBuilder<BankDb>().UseNpgsql(ConnectionString).Options);
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();
}

/// <summary>
/// Every aggregate of a <see cref="KotoDbContext"/> is protected against lost updates by default (runtime B3,
/// probe-b B1), and a lost race is a value for the caller (runtime I5, probe-b I1).
/// </summary>
public sealed class ConcurrencyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private ServiceProvider Service(int maxAttempts = 3)
    {
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseNpgsql(postgres.ConnectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<OpenAccount>, OpenAccountHandler>();
        services.AddTransient<ICommandHandler<WithdrawMoney>, WithdrawMoneyHandler>();
        services.AddTransient<ICommandHandler<AddToBasket>, AddToBasketHandler>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private BankDb NewDb() => new(new DbContextOptionsBuilder<BankDb>().UseNpgsql(postgres.ConnectionString).Options);

    private async Task<AccountId> OpenAccount(int balance)
    {
        var id = AccountId.New();
        await using var db = NewDb();
        db.Accounts.Add(new Account(id, balance));
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Parallel_withdrawals_never_take_the_balance_below_zero()
    {
        var id = await OpenAccount(balance: 10);
        await using var service = Service(maxAttempts: 10);

        var results = await Concurrently.SendAsync(service, 10, _ => new WithdrawMoney(id, 7));

        await using var db = NewDb();
        var account = await db.Accounts.SingleAsync(a => a.Id == id);
        account.Balance.Should().Be(3);
        results.Count(r => r.IsSuccess).Should().Be(1);
        results.Where(r => r.IsFailure).Select(r => r.FirstError.Code)
            .Should().OnlyContain(code => code == "bank.account.not-enough-money" || code == "general.aggregate.conflict");
    }

    [Fact]
    public async Task A_lost_update_is_a_concurrency_exception_from_the_unit_of_work()
    {
        var id = await OpenAccount(balance: 10);
        await using var service = Service();
        await using var first = service.CreateAsyncScope();
        await using var second = service.CreateAsyncScope();
        var a1 = await first.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().GetByIdAsync(id);
        var a2 = await second.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().GetByIdAsync(id);

        a1!.Withdraw(7).IsSuccess.Should().BeTrue();
        a2!.Withdraw(7).IsSuccess.Should().BeTrue();
        await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        var act = () => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        (await act.Should().ThrowAsync<DBConcurrencyException>())
            .Which.InnerException.Should().BeOfType<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task A_change_of_a_child_entity_alone_is_checked_against_the_aggregate()
    {
        var id = BasketId.New();
        await using (var db = NewDb())
        {
            db.Baskets.Add(new Basket(id));
            await db.SaveChangesAsync();
        }

        await using var service = Service(maxAttempts: 5);
        var results = await Concurrently.SendAsync(service, 6, i => new AddToBasket(id, $"item-{i}"));

        await using var check = NewDb();
        (await check.Set<BasketLine>().CountAsync(l => EF.Property<BasketId>(l, "BasketId") == id))
            .Should().Be(Basket.Limit);
        results.Count(r => r.IsSuccess).Should().Be(Basket.Limit);
    }

    [Fact]
    public async Task A_change_of_an_owned_value_alone_is_checked_too()
    {
        var id = await OpenAccount(balance: 10);
        await using var first = NewDb();
        await using var second = NewDb();
        var a1 = await first.Accounts.SingleAsync(a => a.Id == id);
        var a2 = await second.Accounts.SingleAsync(a => a.Id == id);

        a1.Rename("ann");
        a2.Rename("bob");
        await first.SaveChangesAsync();
        var act = () => second.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task An_aggregate_that_opted_out_is_last_writer_wins()
    {
        var id = new NoteId(Guid.NewGuid());
        await using (var db = NewDb())
        {
            db.Notes.Add(new Note(id, "draft"));
            await db.SaveChangesAsync();
        }

        await using var first = NewDb();
        await using var second = NewDb();
        (await first.Notes.SingleAsync(n => n.Id == id)).Write("first");
        (await second.Notes.SingleAsync(n => n.Id == id)).Write("second");
        await first.SaveChangesAsync();
        await second.SaveChangesAsync();

        await using var check = NewDb();
        (await check.Notes.SingleAsync(n => n.Id == id)).Text.Should().Be("second");
    }

    [Fact]
    public void On_postgres_the_token_is_the_xmin_system_column_so_the_schema_does_not_change()
    {
        using var db = NewDb();

        var token = db.Model.FindEntityType(typeof(Account))!.GetProperties().Single(p => p.IsConcurrencyToken);

        token.ClrType.Should().Be<uint>();
        token.GetColumnName().Should().Be("xmin");
        db.Model.FindEntityType(typeof(Note))!.GetProperties().Should().NotContain(p => p.IsConcurrencyToken);
    }

    [Fact]
    public async Task A_duplicate_key_is_answered_with_already_exists_not_an_exception()
    {
        var id = AccountId.New();
        await using var service = Service(maxAttempts: 2);
        await using (var scope = service.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenAccount(id, 10)))
                .IsSuccess.Should().BeTrue();

        await using var again = service.CreateAsyncScope();
        var result = await again.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenAccount(id, 10));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("general.aggregate.already-exists");
    }
}
