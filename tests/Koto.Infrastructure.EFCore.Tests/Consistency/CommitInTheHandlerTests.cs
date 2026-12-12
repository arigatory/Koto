using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

/// <summary>Opens a ticket, commits the unit of work itself, then opens a second one.</summary>
public sealed record OpenTwoTickets(string Tag) : ICommand;

public sealed class OpenTwoTicketsHandler(IRepository<Ticket, TicketId> tickets, IUnitOfWork unitOfWork) : ICommandHandler<OpenTwoTickets>
{
    public async Task<AppResult> HandleAsync(OpenTwoTickets command, CancellationToken ct = default)
    {
        tickets.Add(Ticket.Open("ok", command.Tag + "-first"));
        await unitOfWork.CommitAsync(ct);
        tickets.Add(Ticket.Open("ok", command.Tag + "-second"));
        return AppResult.Ok;
    }
}

/// <summary>
/// Owner decision 5.6: a command never commits by itself. On EF Core a commit from the handler committed the first
/// half of the command on its own, and the behavior then opened a second transaction for the rest. Now it throws, and
/// the command's transaction rolls back whole.
/// </summary>
public sealed class CommitInTheHandlerTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<TicketDb>(o => o.UseNpgsql(_postgres.GetConnectionString()));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<OpenTwoTickets>, OpenTwoTicketsHandler>();
        services.AddTransient<IDomainEventHandler<TicketOpened>, OnTicketOpened>();
        _services = services.BuildServiceProvider(validateScopes: true);

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TicketDb>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task A_commit_from_the_handler_throws_and_nothing_of_the_command_commits()
    {
        var tag = Guid.NewGuid().ToString("N");
        await using var scope = _services.CreateAsyncScope();

        var send = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenTwoTickets(tag));

        var failure = await send.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain("IUnitOfWork.CommitAsync was called by OpenTwoTickets");
        (await TicketsAsync(tag)).Should().Be(0);
    }

    private async Task<long> TicketsAsync(string tag)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM tickets WHERE \"Tag\" LIKE $1", connection);
        command.Parameters.AddWithValue(tag + "%");
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
