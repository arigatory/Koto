using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine;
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

public sealed record AccountAnnounced : IntegrationEvent
{
    public const string Topic = "wallet.account-announced";

    public string Label { get; init; } = "";
}

public static class AccountAnnouncedHandler
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Seen = new();

    public static int Count(string label) => Seen.GetValueOrDefault(label);

    public static void Handle(AccountAnnounced announced) => Seen.AddOrUpdate(announced.Label, 1, (_, n) => n + 1);
}

public sealed record AccountRefused(string Label) : Koto.Domain.Error("wallet.account.refused", "Refused.");

/// <summary>Opens an account, announces it to other services, then fails or succeeds as told.</summary>
public sealed record OpenAndAnnounceCommand(string Label, bool Fail) : ICommand;

public sealed class OpenAndAnnounceCommandHandler(
    IEventSourcedRepository<Account, AccountId> accounts, IIntegrationEventPublisher publisher)
    : ICommandHandler<OpenAndAnnounceCommand>
{
    public async Task<AppResult> HandleAsync(OpenAndAnnounceCommand command, CancellationToken ct = default)
    {
        accounts.Append(Account.Open());
        await publisher.PublishAsync(new AccountAnnounced { Label = command.Label, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        if (command.Fail)
            return new AccountRefused(command.Label);
        return Koto.Domain.Result.Ok;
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
            .UseWolverine(opts => opts.Discovery.IncludeAssembly(typeof(CreditAccountHandler).Assembly))
            .ConfigureServices(services =>
            {
                services.AddKotoMarten(connection);
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true); // a test host: no consumers to deduplicate
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(CreditAccountHandler).Assembly);
            })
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

    // Runtime B2 of the 2026-12 review: an integration event leaves with the commit of the Marten session, never
    // without it.
    [Fact]
    public async Task An_integration_event_of_a_command_that_failed_does_not_leave_the_service()
    {
        var label = Guid.NewGuid().ToString("N");

        (await SendAsync(new OpenAndAnnounceCommand(label, Fail: true))).IsFailure.Should().BeTrue();

        await Task.Delay(TimeSpan.FromSeconds(3));
        AccountAnnouncedHandler.Count(label).Should().Be(0);
    }

    [Fact]
    public async Task An_integration_event_of_a_command_that_succeeded_leaves_once_with_the_commit()
    {
        var label = Guid.NewGuid().ToString("N");

        (await SendAsync(new OpenAndAnnounceCommand(label, Fail: false))).IsSuccess.Should().BeTrue();

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && AccountAnnouncedHandler.Count(label) == 0)
            await Task.Delay(100);
        await Task.Delay(TimeSpan.FromSeconds(2));
        AccountAnnouncedHandler.Count(label).Should().Be(1);
    }

    private async Task<AppResult> SendAsync(ICommand command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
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
