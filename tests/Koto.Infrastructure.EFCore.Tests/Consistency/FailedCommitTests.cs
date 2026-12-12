using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Koto.Tests.Shared;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

// --- A ticket opened by a command; the handler of its event refuses, throws or opens another ticket, as it says ---

public sealed record TicketId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static TicketId New() => new(Guid.NewGuid());
}

public sealed record TicketOpened(TicketId Ticket, string Mode, string Tag) : DomainEvent;

public sealed record TicketRefused(string Tag) : Error("tickets.ticket.refused", "The ticket is refused.");

public sealed class Ticket : AggregateRoot<TicketId>
{
    private Ticket() { }

    public string Tag { get; private set; } = "";

    public static Ticket Open(string mode, string tag)
    {
        var ticket = new Ticket { Id = TicketId.New(), Tag = tag };
        ticket.AddDomainEvent(new TicketOpened(ticket.Id, mode, tag));
        return ticket;
    }
}

public sealed class TicketDb(DbContextOptions<TicketDb> options) : KotoDbContext(options)
{
    public DbSet<Ticket> Tickets => Set<Ticket>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Ticket>(b =>
        {
            b.ToTable("tickets");
            b.HasKey(t => t.Id);
        });
}

/// <summary>"refuse" refuses, "throw" throws, "cycle" opens one more ticket of the same mode (forever), "ok" agrees.</summary>
public sealed class OnTicketOpened(IRepository<Ticket, TicketId> tickets) : IDomainEventHandler<TicketOpened>
{
    public Task<AppResult> HandleAsync(TicketOpened opened, CancellationToken ct)
    {
        switch (opened.Mode)
        {
            case "refuse":
                return Task.FromResult<AppResult>(new TicketRefused(opened.Tag));
            case "throw":
                throw new InvalidOperationException("The handler of the ticket broke.");
            case "cycle":
                tickets.Add(Ticket.Open("cycle", opened.Tag + "+"));
                break;
        }

        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>Writes a row with its own SQL in the command's transaction, then opens a ticket.</summary>
public sealed record OpenTicket(string Mode, string Tag) : ICommand;

public sealed class OpenTicketHandler(IRepository<Ticket, TicketId> tickets, TicketDb db) : ICommandHandler<OpenTicket>
{
    public async Task<AppResult> HandleAsync(OpenTicket command, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlAsync($"INSERT INTO ticket_audit(tag) VALUES ({command.Tag})", ct);
        tickets.Add(Ticket.Open(command.Mode, command.Tag));
        return AppResult.Ok;
    }
}

/// <summary>
/// review4-runtime blocker 1, checked on EF Core: a command whose commit fails before COMMIT — a domain event handler
/// refuses, throws, or the handlers never stop — leaves nothing to the next command of the scope, and its connection
/// leaves the transaction. A failed direct commit forgets the attempt by itself.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class FailedCommitTests : IAsyncLifetime
{
    private string _connectionString = "";

    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestPostgres.CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<TicketDb>(o => o.UseNpgsql(_connectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<OpenTicket>, OpenTicketHandler>();
        services.AddTransient<IDomainEventHandler<TicketOpened>, OnTicketOpened>();
        _services = services.BuildServiceProvider(validateScopes: true);

        await using var scope = _services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TicketDb>().Database;
        await database.EnsureCreatedAsync();
        await database.ExecuteSqlRawAsync("CREATE TABLE ticket_audit(tag text)");
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
    }

    private async Task<long> ScalarAsync(string sql, string? tag = null)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        if (tag is not null)
            command.Parameters.AddWithValue(tag);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task<long> AuditRowsAsync(string tag) => ScalarAsync("SELECT count(*) FROM ticket_audit WHERE tag = $1", tag);

    private Task<long> TicketsAsync(string tag) => ScalarAsync("""SELECT count(*) FROM tickets WHERE "Tag" LIKE $1 || '%'""", tag);

    private Task<long> IdleInTransactionAsync() =>
        // The container is shared by the assembly: only the connections of this test's database count.
        ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'");

    private static async Task<object> SendAsync(ICqrsDispatcher dispatcher, ICommand command)
    {
        try
        {
            var result = await dispatcher.SendAsync(command);
            return result.IsSuccess ? "ok" : result.FirstError.Code;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    [Theory]
    [InlineData("refuse")]
    [InlineData("throw")]
    [InlineData("cycle")]
    public async Task A_failed_command_leaves_nothing_for_the_next_command_of_the_scope(string mode)
    {
        var failed = $"{mode}-{Guid.NewGuid():N}";
        var next = $"next-{Guid.NewGuid():N}";
        await using var scope = _services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        var first = await SendAsync(dispatcher, new OpenTicket(mode, failed));
        (await IdleInTransactionAsync()).Should().Be(0, "the scope is still alive, but its transaction is over");
        var second = await SendAsync(dispatcher, new OpenTicket("ok", next));

        first.Should().NotBe("ok");
        second.Should().Be("ok");
        (await AuditRowsAsync(failed)).Should().Be(0, "the SQL of the failed command was rolled back with it");
        (await TicketsAsync(failed)).Should().Be(0);
        (await AuditRowsAsync(next)).Should().Be(1);
        (await TicketsAsync(next)).Should().Be(1);
    }

    // Without TransactionBehavior nobody calls RollbackAsync after a failed commit: the commit forgets the attempt
    // itself, so a later commit of the scope writes only what was added after it.
    [Fact]
    public async Task A_failed_direct_commit_rolls_back_and_forgets_the_attempt()
    {
        var failed = $"direct-{Guid.NewGuid():N}";
        var later = $"later-{Guid.NewGuid():N}";
        await using var scope = _services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var tickets = scope.ServiceProvider.GetRequiredService<IRepository<Ticket, TicketId>>();
        var db = scope.ServiceProvider.GetRequiredService<TicketDb>();

        await unitOfWork.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"INSERT INTO ticket_audit(tag) VALUES ({failed})");
        tickets.Add(Ticket.Open("refuse", failed));
        var commit = () => unitOfWork.CommitAsync();
        await commit.Should().ThrowAsync<DomainEventRefusedException>();

        (await IdleInTransactionAsync()).Should().Be(0);
        db.ChangeTracker.Entries().Should().BeEmpty("the context forgot the attempt, as after RollbackAsync");
        tickets.Add(Ticket.Open("ok", later));
        await unitOfWork.CommitAsync();

        (await AuditRowsAsync(failed)).Should().Be(0);
        (await TicketsAsync(failed)).Should().Be(0, "the refused ticket is not written by the later commit");
        (await TicketsAsync(later)).Should().Be(1);
    }
}
