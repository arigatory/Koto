using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

/// <summary>Providers without <c>xmin</c> get a <c>Version</c> column that Koto increments on every change of the aggregate.</summary>
public sealed class VersionCounterTests : IDisposable
{
    private readonly SqliteConnection _keepAlive = new($"Data Source=koto-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");

    public VersionCounterTests()
    {
        _keepAlive.Open();
        using var db = NewDb();
        db.Database.EnsureCreated();
    }

    public void Dispose() => _keepAlive.Dispose();

    private BankDb NewDb() => new(new DbContextOptionsBuilder<BankDb>().UseSqlite(_keepAlive.ConnectionString).Options);

    [Fact]
    public void The_token_is_a_version_counter()
    {
        using var db = NewDb();

        var token = db.Model.FindEntityType(typeof(Account))!.GetProperties().Single(p => p.IsConcurrencyToken);

        token.Name.Should().Be("Version");
        token.ClrType.Should().Be<long>();
    }

    [Fact]
    public async Task Every_save_of_a_changed_aggregate_increments_the_version_and_a_stale_copy_conflicts()
    {
        var id = AccountId.New();
        await using (var db = NewDb())
        {
            db.Accounts.Add(new Account(id, 10));
            await db.SaveChangesAsync();
        }

        await using var first = NewDb();
        await using var second = NewDb();
        var a1 = await first.Accounts.SingleAsync(a => a.Id == id);
        var a2 = await second.Accounts.SingleAsync(a => a.Id == id);
        a1.Withdraw(7).IsSuccess.Should().BeTrue();
        a2.Withdraw(7).IsSuccess.Should().BeTrue();
        await first.SaveChangesAsync();
        var act = () => second.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
        first.Entry(a1).Property<long>("Version").CurrentValue.Should().Be(1);
    }

    [Fact]
    public async Task A_new_child_entity_increments_the_version_of_its_aggregate()
    {
        var id = BasketId.New();
        await using (var db = NewDb())
        {
            db.Baskets.Add(new Basket(id));
            await db.SaveChangesAsync();
        }

        await using var first = NewDb();
        await using var second = NewDb();
        (await first.Baskets.SingleAsync(b => b.Id == id)).Add("tea").IsSuccess.Should().BeTrue();
        (await second.Baskets.SingleAsync(b => b.Id == id)).Add("milk").IsSuccess.Should().BeTrue();
        await first.SaveChangesAsync();
        var act = () => second.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }
}
