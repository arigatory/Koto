using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Wolverine;

namespace Koto.Messaging.Wolverine.Tests;

/// <summary>
/// Owner's finding 1 of round 5 (review5-runtime 1), without a database: in the flow of a consumer's message only an
/// attempt of the consumer's command commits. The consumer runs through the real dispatcher and
/// <c>TransactionBehavior</c>; the unit of work asks the sensor as EF Core's and Marten's do.
/// </summary>
public sealed class OneCommitPerMessageTests
{
    public sealed record SeatBooked(string Seat) : IntegrationEvent;

    public sealed record PrintTicket(string Seat) : ICommand;

    private sealed class Journal
    {
        public List<string> Commits { get; } = [];
        public List<string> Printed { get; } = [];
        public bool AuditBeforeTheTransaction { get; set; }

        /// <summary>Set by the test when the consumer is done with its message.</summary>
        public TaskCompletionSource MessageHandled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A task some step of the message started and did not await.</summary>
        public Task? Outlived { get; set; }

        /// <summary>
        /// What a background loop does long after the message that happened to start it: commits a unit of work of
        /// its own scope and sends a command.
        /// </summary>
        public void StartATaskThatOutlivesTheMessage(IServiceScopeFactory scopes, string name) =>
            Outlived = Task.Run(async () =>
            {
                await MessageHandled.Task;
                await using var later = scopes.CreateAsyncScope();
                var unitOfWork = (JournalUnitOfWork)later.ServiceProvider.GetRequiredService<IUnitOfWork>();
                unitOfWork.Name = name;
                await unitOfWork.CommitAsync();
                unitOfWork.Name = "the command";
                _ = await later.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new PrintTicket(name));
            });
    }

    /// <summary>
    /// A unit of work as the storage packages write one: the commit asks the sensor first, then lets the commit
    /// participants write in its transaction.
    /// </summary>
    private sealed class JournalUnitOfWork(Journal journal, IEnumerable<ICommitParticipant> participants) : IUnitOfWork
    {
        public string Name { get; set; } = "the command";

        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task CommitAsync(CancellationToken ct = default)
        {
            CommandTransaction.EnsureTheCommandCommits();
            foreach (var participant in participants)
                await participant.BeforeCommitAsync(new NoTransaction(), ct);
            journal.Commits.Add(Name);
        }

        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }

    /// <summary>A store that writes its marks in the transaction of the command, and counts them.</summary>
    private sealed class MarksInTransactions(InMemoryProcessedMessageStore inner) : IProcessedMessageStore
    {
        public int Written { get; private set; }

        public TimeSpan ClaimTimeout => inner.ClaimTimeout;

        public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.TryClaimAsync(consumer, messageId, holder, ct);

        public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.RenewAsync(consumer, messageId, holder, ct);

        public Task<bool> TryCompleteInTransactionAsync(
            string consumer, Guid messageId, Guid holder, DbTransaction transaction, CancellationToken ct = default)
        {
            Written++;
            return inner.CompleteAsync(consumer, messageId, holder, ct).ContinueWith(_ => true, TaskScheduler.Default);
        }

        public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.CompleteAsync(consumer, messageId, holder, ct);

        public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.ReleaseAsync(consumer, messageId, holder, ct);
    }

    private sealed class PrintTicketHandler(Journal journal, IServiceScopeFactory scopes) : ICommandHandler<PrintTicket>
    {
        public Task<AppResult> HandleAsync(PrintTicket command, CancellationToken ct = default)
        {
            journal.Printed.Add(command.Seat);
            if (command.Seat == "starts a task")
                journal.StartATaskThatOutlivesTheMessage(scopes, "a task of the handler");
            return Task.FromResult(AppResult.Ok);
        }
    }

    /// <summary>Starts a task in <c>ToCommandAsync</c> and does not await it.</summary>
    private sealed class PrintAndStartATask(ICqrsDispatcher dispatcher, IProcessedMessageStore store, Journal journal, IServiceScopeFactory scopes)
        : IntegrationEventConsumerBase<SeatBooked>(dispatcher, store, NullLogger<IntegrationEventConsumerBase<SeatBooked>>.Instance)
    {
        protected override ValueTask<ICommandBase> ToCommandAsync(SeatBooked booked, CancellationToken ct)
        {
            journal.StartATaskThatOutlivesTheMessage(scopes, "a task of ToCommandAsync");
            return new(new PrintTicket(booked.Seat));
        }
    }

    /// <summary>A dispatcher of the service around Koto's: starts a task before it sends the consumer's command.</summary>
    private sealed class StartsATaskThenSends(ICqrsDispatcher inner, Journal journal, IServiceScopeFactory scopes) : ICqrsDispatcher
    {
        public Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default)
        {
            journal.StartATaskThatOutlivesTheMessage(scopes, "a task of the sending");
            return inner.SendAsync(command, ct);
        }

        public Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
            inner.SendAsync(command, ct);

        public Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
            inner.QueryAsync(query, ct);
    }

    /// <summary>Handles the booking inline, as <c>IMessageBus.InvokeAsync</c> from a handler would.</summary>
    public sealed record Rebook(string Seat) : ICommand;

    private sealed class RebookHandler(IServiceProvider services) : ICommandHandler<Rebook>
    {
        public async Task<AppResult> HandleAsync(Rebook command, CancellationToken ct = default)
        {
            var booked = new SeatBooked(command.Seat) { OccurredAt = DateTimeOffset.UnixEpoch };
            await Consumer<PrintOnBooking>(services).HandleAsync(booked, Delivery(booked), ct);
            return AppResult.Ok;
        }
    }

    /// <summary>A behavior of the service before the transaction: an audit row in a scope of its own.</summary>
    private sealed class Audit<TRequest, TResponse>(Journal journal, IServiceScopeFactory scopes) : IPipelineBehavior<TRequest, TResponse>
    {
        public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
        {
            if (journal.AuditBeforeTheTransaction)
            {
                await using var audit = scopes.CreateAsyncScope();
                var unitOfWork = (JournalUnitOfWork)audit.ServiceProvider.GetRequiredService<IUnitOfWork>();
                unitOfWork.Name = "the audit";
                await unitOfWork.CommitAsync(ct);
            }

            return await next();
        }
    }

    private sealed class PrintOnBooking(ICqrsDispatcher dispatcher, IProcessedMessageStore store)
        : IntegrationEventConsumerBase<SeatBooked>(dispatcher, store, NullLogger<IntegrationEventConsumerBase<SeatBooked>>.Instance)
    {
        protected override ValueTask<ICommandBase> ToCommandAsync(SeatBooked booked, CancellationToken ct) => new(new PrintTicket(booked.Seat));
    }

    /// <summary>Sends a command of its own before it returns one: two commits for one message.</summary>
    private sealed class PrintTwiceOnBooking : IntegrationEventConsumerBase<SeatBooked>
    {
        private readonly ICqrsDispatcher _dispatcher;

        public PrintTwiceOnBooking(ICqrsDispatcher dispatcher, IProcessedMessageStore store)
            : base(dispatcher, store, NullLogger<IntegrationEventConsumerBase<SeatBooked>>.Instance) => _dispatcher = dispatcher;

        protected override async ValueTask<ICommandBase> ToCommandAsync(SeatBooked booked, CancellationToken ct)
        {
            _ = await _dispatcher.SendAsync(new PrintTicket(booked.Seat + "-copy"), ct);
            return new PrintTicket(booked.Seat);
        }
    }

    private static ServiceProvider Service(Journal journal)
    {
        var services = new ServiceCollection();
        services.AddSingleton(journal);
        services.AddSingleton<IProcessedMessageStore>(
            new MarksInTransactions(new InMemoryProcessedMessageStore(Options.Create(new KotoWolverineOptions()))));
        services.AddKotoWolverine(); // the consumer's commit participant
        services.AddScoped<IUnitOfWork, JournalUnitOfWork>();
        services.AddScoped<ICommandHandler<PrintTicket>, PrintTicketHandler>();
        services.AddScoped<ICommandHandler<Rebook>, RebookHandler>();
        services.AddKotoApplication(o =>
        {
            o.AddBehavior(typeof(Audit<,>)).AddTransactionBehavior();
            o.ValidateHandlers = false;
        });
        return services.BuildServiceProvider();
    }

    private static IMessageContext Delivery(SeatBooked booked)
    {
        var context = Substitute.For<IMessageContext>();
        context.Envelope.Returns(new global::Wolverine.Envelope(booked));
        return context;
    }

    private static T Consumer<T>(IServiceProvider scope)
        where T : class =>
        ActivatorUtilities.CreateInstance<T>(scope);

    [Fact]
    public async Task The_message_of_a_consumer_commits_once_with_its_command()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        await using var scope = provider.CreateAsyncScope();
        var booked = new SeatBooked("12A") { OccurredAt = DateTimeOffset.UnixEpoch };

        await Consumer<PrintOnBooking>(scope.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);

        journal.Commits.Should().Equal("the command");
        journal.Printed.Should().Equal("12A");
    }

    // The probe new5/N5 BehaviorProbes without a database: the audit of a behavior before TransactionBehavior commits
    // in the consumer's flow.
    [Fact]
    public async Task A_behavior_that_commits_before_the_commands_transaction_fails_the_message_and_leaves_it_unconsumed()
    {
        var journal = new Journal { AuditBeforeTheTransaction = true };
        await using var provider = Service(journal);
        var booked = new SeatBooked("12A") { OccurredAt = DateTimeOffset.UnixEpoch };

        await using (var first = provider.CreateAsyncScope())
        {
            var handle = () => Consumer<PrintOnBooking>(first.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);

            (await handle.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage($"*a unit of work in this flow committed while {typeof(PrintOnBooking).FullName} was sending its command PrintTicket*")
                .WithMessage("*One unit of work per message*");
        }

        journal.Commits.Should().BeEmpty("the side commit was refused before it wrote anything");
        journal.Printed.Should().BeEmpty();

        // The event is not consumed: the next delivery, without the side commit, does the work.
        journal.AuditBeforeTheTransaction = false;
        await using var retry = provider.CreateAsyncScope();
        await Consumer<PrintOnBooking>(retry.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);

        journal.Printed.Should().Equal("12A");
        journal.Commits.Should().Equal("the command");
    }

    [Fact]
    public async Task A_command_sent_from_ToCommandAsync_does_not_commit()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        await using var scope = provider.CreateAsyncScope();
        var booked = new SeatBooked("12A") { OccurredAt = DateTimeOffset.UnixEpoch };

        var handle = () => Consumer<PrintTwiceOnBooking>(scope.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);

        (await handle.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*a unit of work committed while {typeof(PrintTwiceOnBooking).FullName}.ToCommandAsync ran*");
        journal.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task After_the_message_the_flow_is_not_the_consumers_any_more()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        await using var scope = provider.CreateAsyncScope();
        var booked = new SeatBooked("12A") { OccurredAt = DateTimeOffset.UnixEpoch };

        await Consumer<PrintOnBooking>(scope.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);
        var unitOfWork = (JournalUnitOfWork)scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        unitOfWork.Name = "after the message";
        await unitOfWork.CommitAsync();

        journal.Commits.Should().Equal("the command", "after the message");
    }

    // ADR-042: a consumer invoked inside a command does not hide that command; its command is a nested one.
    [Fact]
    public async Task A_consumer_invoked_inside_a_command_does_not_send_its_command()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        await using var scope = provider.CreateAsyncScope();

        var send = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Rebook("12A"));

        (await send.Should().ThrowAsync<NestedCommandException>()).WithMessage("*PrintTicket was sent from inside Rebook*");
        journal.Printed.Should().BeEmpty();
        journal.Commits.Should().BeEmpty();
    }

    // ── The mark of a step does not outlive the step (orchestrator's review of round 5) ──

    // A task ToCommandAsync started and did not await (a lazy background loop, a timer): once the message is handled
    // it commits and sends commands like any other code.
    [Fact]
    public async Task A_task_started_in_ToCommandAsync_is_free_once_the_message_is_handled()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        await using var scope = provider.CreateAsyncScope();
        var booked = new SeatBooked("12A") { OccurredAt = DateTimeOffset.UnixEpoch };

        await Consumer<PrintAndStartATask>(scope.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);
        journal.MessageHandled.SetResult();
        await journal.Outlived!;

        journal.Commits.Should().Equal("the command", "a task of ToCommandAsync", "the command");
        journal.Printed.Should().Equal("12A", "a task of ToCommandAsync");
    }

    [Fact]
    public async Task A_task_started_while_the_command_was_sent_is_free_once_the_message_is_handled()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        await using var scope = provider.CreateAsyncScope();
        var booked = new SeatBooked("12A") { OccurredAt = DateTimeOffset.UnixEpoch };
        var consumer = new PrintOnBooking(
            new StartsATaskThenSends(
                scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>(), journal, provider.GetRequiredService<IServiceScopeFactory>()),
            provider.GetRequiredService<IProcessedMessageStore>());

        await consumer.HandleAsync(booked, Delivery(booked), CancellationToken.None);
        journal.MessageHandled.SetResult();
        await journal.Outlived!;

        journal.Commits.Should().Equal("the command", "a task of the sending", "the command");
    }

    // Such a task still holds the pending mark of the message it started in. Its own commit is not the commit of the
    // consumer's command, so the mark does not go into it.
    [Fact]
    public async Task A_task_that_outlives_the_message_does_not_carry_its_mark_into_a_commit_of_its_own()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var marks = (MarksInTransactions)provider.GetRequiredService<IProcessedMessageStore>();
        await using var scope = provider.CreateAsyncScope();
        var booked = new SeatBooked("starts a task") { OccurredAt = DateTimeOffset.UnixEpoch };

        await Consumer<PrintOnBooking>(scope.ServiceProvider).HandleAsync(booked, Delivery(booked), CancellationToken.None);
        marks.Written.Should().Be(1, "the commit of the consumer's command carried the mark");
        journal.MessageHandled.SetResult();
        await journal.Outlived!;

        journal.Commits.Should().Equal("the command", "a task of the handler", "the command");
        marks.Written.Should().Be(1, "neither the task's own commit nor the command it sent is the consumer's command");
    }
}
