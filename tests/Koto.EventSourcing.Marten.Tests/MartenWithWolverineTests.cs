using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;
using Wolverine;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record CreditAccount(int Coins);

/// <summary>A Wolverine handler of a Marten service, written the way a Koto service writes it.</summary>
public static class CreditAccountHandler
{
    public static readonly TaskCompletionSource<AccountId> Credited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task Handle(
        CreditAccount command, IEventSourcedRepository<Account, AccountId> accounts, IUnitOfWork unitOfWork, CancellationToken ct)
    {
        var account = Account.Open();
        account.Move(command.Coins);
        accounts.Append(account);
        await unitOfWork.CommitAsync(ct);
        Credited.TrySetResult(account.Id);
    }
}

/// <summary>
/// Marten and the Wolverine outbox share Weasel, their database library. Koto 0.5.0-preview.4 shipped Marten on
/// Weasel 9 next to WolverineFx on Weasel 8, and a service with both failed at start (TypeLoadException on
/// Weasel.Core.IAdvisoryLock). This host loads both packages, as such a service does.
/// </summary>
public sealed class MartenWithWolverineTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var connection = _postgres.GetConnectionString();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(connection);
                opts.Discovery.IncludeAssembly(typeof(CreditAccountHandler).Assembly);
            })
            .ConfigureServices(services => services.AddKotoMarten(connection))
            .StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _postgres.DisposeAsync();
    }

    // Wolverine 6 refuses a handler whose dependencies need service location; Marten registers its session with
    // a factory. The repository and the unit of work must also share one session, or the events are not saved.
    [Fact]
    public async Task A_wolverine_handler_can_take_the_event_sourced_repository_and_the_unit_of_work()
    {
        await _host.Services.GetRequiredService<IMessageBus>().InvokeAsync(new CreditAccount(7));

        var id = await CreditAccountHandler.Credited.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await using var read = _host.Services.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(id))!
            .Balance.Should().Be(7);
    }

    [Fact]
    public async Task A_service_with_Marten_and_the_Wolverine_outbox_starts_and_commits_events()
    {
        var account = Account.Open();
        account.Move(5);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        await using var read = _host.Services.CreateAsyncScope();
        var stored = await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id);
        stored!.Balance.Should().Be(5);
    }
}
