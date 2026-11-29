using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;
using Wolverine;

namespace Koto.EventSourcing.Marten.Tests;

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
            .UseWolverine(opts => opts.UseKotoDurableOutbox(connection))
            .ConfigureServices(services => services.AddKotoMarten(connection))
            .StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _postgres.DisposeAsync();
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
