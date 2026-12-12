using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// The sensor at the point of the write (ADR-042), checked on the in-memory store as on EF Core and Marten: a commit of
/// the unit of work in the flow of a Wolverine handler, outside the transaction of a command, throws and writes
/// nothing; the command that handler sends commits.
/// </summary>
public sealed class InMemoryWolverineHandlerTests
{
    private sealed class Memo : AggregateRoot<Guid>
    {
        private Memo(Guid id, string text) : base(id) => Text = text;

        public string Text { get; }

        public static Memo Write(string text) => new(Guid.NewGuid(), text);
    }

    private sealed class InMemoryMemos(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Memo, Guid>(unitOfWork)
    {
        public IEnumerable<Memo> All() => Where(_ => true);
    }

    private sealed record WriteMemo(string Text) : ICommand;

    private sealed class WriteMemoHandler(InMemoryMemos memos) : ICommandHandler<WriteMemo>
    {
        public Task<AppResult> HandleAsync(WriteMemo command, CancellationToken ct = default)
        {
            memos.Add(Memo.Write(command.Text));
            return Task.FromResult(AppResult.Ok);
        }
    }

    /// <summary>The message the Wolverine handler of these tests handles.</summary>
    private sealed record MemoRequested(string Text);

    private static ServiceProvider Service()
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<InMemoryMemos>();
        services.AddScoped<ICommandHandler<WriteMemo>, WriteMemoHandler>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        return services.BuildServiceProvider();
    }

    private static IEnumerable<string> Stored(ServiceProvider provider)
    {
        using var reading = provider.CreateScope();
        return reading.ServiceProvider.GetRequiredService<InMemoryMemos>().All().Select(m => m.Text).ToList();
    }

    [Fact]
    public async Task A_commit_in_the_flow_of_a_wolverine_handler_throws_and_writes_nothing()
    {
        await using var provider = Service();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<InMemoryMemos>().Add(Memo.Write("by hand"));
        var commit = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        // What Koto.Messaging.Wolverine puts around the code of every Wolverine handler.
        var run = WolverineHandlerFlow.Enter(typeof(MemoRequested));
        try
        {
            (await commit.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
                "*InMemoryUnitOfWork was saved while Wolverine handled MemoRequested, outside the transaction of a command*" +
                "nothing was written*a Wolverine handler sends a command through ICqrsDispatcher*");
        }
        finally
        {
            WolverineHandlerFlow.Leave(run);
        }

        Stored(provider).Should().BeEmpty();
    }

    [Fact]
    public async Task The_command_a_wolverine_handler_sends_commits()
    {
        await using var provider = Service();
        using var scope = provider.CreateScope();

        var run = WolverineHandlerFlow.Enter(typeof(MemoRequested));
        try
        {
            var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new WriteMemo("by a command"));
            result.IsSuccess.Should().BeTrue();
        }
        finally
        {
            WolverineHandlerFlow.Leave(run);
        }

        Stored(provider).Should().Equal("by a command");
    }

    [Fact]
    public async Task Outside_a_wolverine_handler_a_commit_by_hand_writes_as_before()
    {
        await using var provider = Service();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<InMemoryMemos>().Add(Memo.Write("by hand"));

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Stored(provider).Should().Equal("by hand");
    }
}
