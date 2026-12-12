using System.Data.Common;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// A second creation under a stored id answers as PostgreSQL does (23505): <c>TransactionBehavior</c> repeats the
/// command, and then either the handler answers with a rule of the domain or, after five attempts, the answer is
/// <c>general.aggregate.already-exists</c>.
/// </summary>
public sealed class InMemoryDuplicateKeyTests
{
    private sealed record PurseId(Guid Value) : StronglyTypedId<Guid>(Value);

    private sealed record PurseAlreadyOpened(Guid PurseId) : Error("purses.purse.already-opened", "The purse is open.");

    private sealed class Purse : AggregateRoot<PurseId>
    {
        private Purse(PurseId id) : base(id) { }

        public static Purse Open(Guid id) => new(new PurseId(id));
    }

    private sealed class Purses(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Purse, PurseId>(unitOfWork);

    // Adds without looking: only the key stands between two purses of one id.
    private sealed record OpenBlindly(Guid Id) : ICommand;

    private sealed class OpenBlindlyHandler(IRepository<Purse, PurseId> purses, Attempts attempts) : ICommandHandler<OpenBlindly>
    {
        public Task<AppResult> HandleAsync(OpenBlindly command, CancellationToken ct = default)
        {
            attempts.Add();
            purses.Add(Purse.Open(command.Id));
            return Task.FromResult(AppResult.Ok);
        }
    }

    // Looks first, as a handler that knows its repeats does.
    private sealed record OpenOnce(Guid Id) : ICommand;

    private sealed class OpenOnceHandler(IRepository<Purse, PurseId> purses, Attempts attempts) : ICommandHandler<OpenOnce>
    {
        public async Task<AppResult> HandleAsync(OpenOnce command, CancellationToken ct = default)
        {
            attempts.Add();
            var found = await purses.GetByIdAsync(new PurseId(command.Id), ct);
            await attempts.MeetAsync();
            if (found is not null)
                return new PurseAlreadyOpened(command.Id);
            purses.Add(Purse.Open(command.Id));
            return AppResult.Ok;
        }
    }

    // Counts the attempts; the first two readers wait for each other, so that both have read "no purse".
    private sealed class Attempts
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;
        private int _readers;

        public int Count => _count;

        public void Add() => Interlocked.Increment(ref _count);

        public async Task MeetAsync()
        {
            if (Interlocked.Increment(ref _readers) == 2)
                _both.TrySetResult();
            await _both.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static (ServiceProvider Provider, Attempts Attempts) Service()
    {
        var attempts = new Attempts();
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<IRepository<Purse, PurseId>, Purses>();
        services.AddScoped<ICommandHandler<OpenBlindly>, OpenBlindlyHandler>();
        services.AddScoped<ICommandHandler<OpenOnce>, OpenOnceHandler>();
        services.AddSingleton(attempts);
        services.AddKotoApplication(o => o.AddTransactionBehavior());
        return (services.BuildServiceProvider(), attempts);
    }

    private static async Task<AppResult> Send(ServiceProvider provider, ICommand command)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    [Fact]
    public async Task A_creation_repeated_later_answers_already_exists_after_five_attempts()
    {
        var (provider, attempts) = Service();
        var open = new OpenBlindly(Guid.NewGuid());
        (await Send(provider, open)).IsSuccess.Should().BeTrue();

        var second = await Send(provider, open);

        second.IsFailure.Should().BeTrue();
        second.FirstError.Code.Should().Be("general.aggregate.already-exists");
        attempts.Count.Should().Be(1 + 5);
    }

    [Fact]
    public async Task Of_two_creations_at_once_one_is_repeated_and_answered_by_the_handler()
    {
        var (provider, attempts) = Service();
        var open = new OpenOnce(Guid.NewGuid());

        var answers = await Task.WhenAll(Task.Run(() => Send(provider, open)), Task.Run(() => Send(provider, open)));

        answers.Where(answer => answer.IsSuccess).Should().ContainSingle();
        answers.Single(answer => answer.IsFailure).FirstError.Code.Should().Be("purses.purse.already-opened");
        attempts.Count.Should().Be(3);
    }

    [Fact]
    public async Task A_unit_of_work_that_loses_the_key_throws_what_a_database_throws()
    {
        var store = new InMemoryStore();
        var id = Guid.NewGuid();
        var (first, second) = (new InMemoryUnitOfWork(store), new InMemoryUnitOfWork(store));
        new Purses(first).Add(Purse.Open(id));
        new Purses(second).Add(Purse.Open(id));
        await first.CommitAsync();

        var lost = await Record.ExceptionAsync(() => second.CommitAsync());

        lost.Should().BeAssignableTo<DbException>().Which.SqlState.Should().Be("23505");
        lost!.Message.Should().Contain("is already stored: an aggregate is added once");
    }
}
