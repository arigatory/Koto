using System.Data;
using AwesomeAssertions;
using JasperFx;
using Koto.Application;
using Koto.Domain;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record InsufficientCoins() : Error("wallet.account.insufficient-coins", "Not enough coins.");

/// <summary>
/// Runtime B3 of the 2026-12 review (Marten): two commands that load the same aggregate and both change it must not
/// both win. The second commit is a concurrency conflict, thrown as <see cref="DBConcurrencyException"/> — the contract
/// the retrying TransactionBehavior recognises (ADR-029, ADR-030).
/// </summary>
public sealed class OptimisticConcurrencyTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKotoMartenWithoutOutbox(_postgres.GetConnectionString());
        _provider = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    private async Task<Account> SavedAccountAsync(int coins)
    {
        var account = Account.Open();
        account.Move(coins);
        await using var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return account;
    }

    private static Result Withdraw(Account account, int coins)
    {
        if (account.Balance < coins)
            return new InsufficientCoins();
        account.Move(-coins);
        return Result.Ok;
    }

    [Fact]
    public async Task Two_concurrent_withdrawals_cannot_overdraw_the_account()
    {
        var account = await SavedAccountAsync(10);

        await using var first = _provider.CreateAsyncScope();
        await using var second = _provider.CreateAsyncScope();
        var firstRepository = first.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var secondRepository = second.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var firstCopy = (await firstRepository.GetByIdAsync(account.Id))!;
        var secondCopy = (await secondRepository.GetByIdAsync(account.Id))!;
        Withdraw(firstCopy, 7).IsSuccess.Should().BeTrue();
        Withdraw(secondCopy, 7).IsSuccess.Should().BeTrue();
        firstRepository.Append(firstCopy);
        secondRepository.Append(secondCopy);

        await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        var conflict = () => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        (await conflict.Should().ThrowAsync<DBConcurrencyException>())
            .Which.Message.Should().Contain(account.Id.Value.ToString());
        await using var read = _provider.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id))!
            .Balance.Should().Be(3);
    }

    [Fact]
    public async Task SaveAsync_of_a_stale_copy_is_a_conflict_too()
    {
        var account = await SavedAccountAsync(10);
        await using var first = _provider.CreateAsyncScope();
        await using var second = _provider.CreateAsyncScope();
        var firstRepository = first.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var secondRepository = second.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var firstCopy = (await firstRepository.GetByIdAsync(account.Id))!;
        var secondCopy = (await secondRepository.GetByIdAsync(account.Id))!;
        firstCopy.Move(1);
        secondCopy.Move(1);

        await firstRepository.SaveAsync(firstCopy);
        var conflict = () => secondRepository.SaveAsync(secondCopy);

        await conflict.Should().ThrowAsync<DBConcurrencyException>();
    }

    [Fact]
    public async Task Two_aggregates_started_with_the_same_id_conflict()
    {
        // The same identity twice: e.g. a command retried with the id chosen by the client.
        var id = Guid.NewGuid();
        var account = Account.Open(id);
        var twin = Account.Open(id);
        await using var first = _provider.CreateAsyncScope();
        await using var second = _provider.CreateAsyncScope();
        first.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
        second.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(twin);

        await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        var conflict = () => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        await conflict.Should().ThrowAsync<DBConcurrencyException>();
    }

    [Fact]
    public async Task The_version_counts_the_stored_events_and_moves_with_each_commit()
    {
        var account = Account.Open();
        account.Move(5);
        account.Version.Should().Be(0, "nothing is stored yet");

        await using (var scope = _provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        account.Version.Should().Be(2);
        await using var read = _provider.CreateAsyncScope();
        var repository = read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var loaded = (await repository.GetByIdAsync(account.Id))!;
        loaded.Version.Should().Be(2);
        loaded.Move(1);
        await repository.SaveAsync(loaded);
        loaded.Version.Should().Be(3);
    }

    [Fact]
    public void The_schema_is_created_and_updated_but_never_dropped_by_default()
    {
        _provider.GetRequiredService<StoreOptions>().AutoCreateSchemaObjects.Should().Be(AutoCreate.CreateOrUpdate);
    }
}
