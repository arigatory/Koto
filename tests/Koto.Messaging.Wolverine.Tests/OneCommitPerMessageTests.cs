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
    }

    private sealed class JournalUnitOfWork(Journal journal) : IUnitOfWork
    {
        public string Name { get; set; } = "the command";

        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct = default)
        {
            CommandTransaction.EnsureTheCommandCommits();
            journal.Commits.Add(Name);
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class PrintTicketHandler(Journal journal) : ICommandHandler<PrintTicket>
    {
        public Task<AppResult> HandleAsync(PrintTicket command, CancellationToken ct = default)
        {
            journal.Printed.Add(command.Seat);
            return Task.FromResult(AppResult.Ok);
        }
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
        services.AddSingleton<IProcessedMessageStore>(new InMemoryProcessedMessageStore(Options.Create(new KotoWolverineOptions())));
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
}
