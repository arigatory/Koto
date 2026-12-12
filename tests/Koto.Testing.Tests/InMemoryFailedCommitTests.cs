using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// review4-runtime blocker 1, checked on the in-memory store: a command whose commit fails — a domain event handler
/// refuses or throws — leaves nothing to the next command of the scope.
/// </summary>
public class InMemoryFailedCommitTests
{
    private sealed record NoteWritten(Guid NoteId, string Mode) : DomainEvent;

    private sealed record NoteRefused() : Error("notes.note.refused", "The note is refused.");

    private sealed class Note : AggregateRoot<Guid>
    {
        private Note(Guid id, string text) : base(id) => Text = text;

        public string Text { get; }

        public static Note Write(string text, string mode)
        {
            var note = new Note(Guid.NewGuid(), text);
            note.AddDomainEvent(new NoteWritten(note.Id, mode));
            return note;
        }
    }

    private sealed class InMemoryNotes(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Note, Guid>(unitOfWork)
    {
        public IEnumerable<Note> All() => Where(_ => true);
    }

    private sealed class OnNoteWritten : IDomainEventHandler<NoteWritten>
    {
        public Task<AppResult> HandleAsync(NoteWritten written, CancellationToken ct) => written.Mode switch
        {
            "refuse" => Task.FromResult<AppResult>(new NoteRefused()),
            "throw" => throw new InvalidOperationException("The handler of the note broke."),
            _ => Task.FromResult(AppResult.Ok),
        };
    }

    private sealed record WriteNote(string Text, string Mode) : ICommand;

    private sealed class WriteNoteHandler(InMemoryNotes notes) : ICommandHandler<WriteNote>
    {
        public Task<AppResult> HandleAsync(WriteNote command, CancellationToken ct = default)
        {
            notes.Add(Note.Write(command.Text, command.Mode));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record WriteTwoNotes(string Text) : ICommand;

    private sealed class WriteTwoNotesHandler(InMemoryNotes notes, IUnitOfWork unitOfWork) : ICommandHandler<WriteTwoNotes>
    {
        public async Task<AppResult> HandleAsync(WriteTwoNotes command, CancellationToken ct = default)
        {
            notes.Add(Note.Write(command.Text + "-first", "ok"));
            await unitOfWork.CommitAsync(ct);
            notes.Add(Note.Write(command.Text + "-second", "ok"));
            return AppResult.Ok;
        }
    }

    // Owner decision 5.6, as on EF Core and Marten: only the behavior commits a command.
    [Fact]
    public async Task A_commit_from_the_handler_throws_and_writes_nothing()
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<InMemoryNotes>();
        services.AddScoped<ICommandHandler<WriteTwoNotes>, WriteTwoNotesHandler>();
        services.AddScoped<IDomainEventHandler<NoteWritten>, OnNoteWritten>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var send = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new WriteTwoNotes("two"));
            (await send.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("*a unit of work in this flow committed while the transaction of WriteTwoNotes is open*");
        }

        using var reading = provider.CreateScope();
        reading.ServiceProvider.GetRequiredService<InMemoryNotes>().All().Should().BeEmpty();
    }

    [Theory]
    [InlineData("refuse")]
    [InlineData("throw")]
    public async Task A_failed_command_leaves_nothing_for_the_next_command_of_the_scope(string mode)
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<InMemoryNotes>();
        services.AddScoped<ICommandHandler<WriteNote>, WriteNoteHandler>();
        services.AddScoped<IDomainEventHandler<NoteWritten>, OnNoteWritten>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            var first = await Record.ExceptionAsync(async () =>
                (await dispatcher.SendAsync(new WriteNote("failed", mode))).IsSuccess.Should().BeFalse());
            if (mode == "throw")
                first.Should().BeOfType<InvalidOperationException>();
            (await dispatcher.SendAsync(new WriteNote("next", "ok"))).IsSuccess.Should().BeTrue();
        }

        using var reading = provider.CreateScope();
        reading.ServiceProvider.GetRequiredService<InMemoryNotes>().All().Select(n => n.Text).Should().Equal("next");
    }

    // Without TransactionBehavior nobody calls RollbackAsync after a failed commit: the commit forgets the attempt
    // itself, so a later commit of the unit of work writes only what was added after it.
    [Fact]
    public async Task A_failed_direct_commit_forgets_the_attempt()
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<IDomainEventHandler<NoteWritten>, OnNoteWritten>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<InMemoryUnitOfWork>();
        var notes = new InMemoryNotes(unitOfWork);

        notes.Add(Note.Write("refused", "refuse"));
        var commit = () => unitOfWork.CommitAsync();
        await commit.Should().ThrowAsync<DomainEventRefusedException>();
        notes.Add(Note.Write("later", "ok"));
        await unitOfWork.CommitAsync();

        new InMemoryNotes(new InMemoryUnitOfWork(unitOfWork.Store)).All().Select(n => n.Text).Should().Equal("later");
    }
}
