using AwesomeAssertions;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Koto.Messaging.Wolverine.Tests;

public sealed record StampTicket(string Label) : ICommand;

public sealed class StampTicketHandler : ICommandHandler<StampTicket>
{
    public static readonly System.Collections.Concurrent.ConcurrentBag<string> Stamped = [];

    public Task<AppResult> HandleAsync(StampTicket command, CancellationToken ct = default)
    {
        Stamped.Add(command.Label);
        return Task.FromResult<AppResult>(Koto.Domain.Result.Ok);
    }
}

public sealed record TicketArrived(string Label);

/// <summary>"An event from Kafka → a command", the way the README shows it.</summary>
public static class TicketArrivedHandler
{
    public static async Task Handle(TicketArrived arrived, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.SendAsync(new StampTicket(arrived.Label), ct);
        if (result.IsFailure)
            throw new InvalidOperationException(result.FirstError.Message);
    }
}

/// <summary>
/// Runtime N3 of the 2026-12 re-review: a Wolverine handler that takes <see cref="ICqrsDispatcher"/> failed on its first
/// message with <c>InvalidServiceLocationException</c>, because the dispatcher is built from the service provider.
/// </summary>
public class DispatcherInWolverineHandlerTests
{
    [Fact]
    public async Task A_Wolverine_handler_sends_a_command_through_the_dispatcher()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(TicketArrivedHandler));
                opts.UseKotoInProcessMessaging();
            })
            .ConfigureServices(services =>
            {
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
                // Only this test's handler: the test assembly holds commands of other tests.
                services.AddKotoApplication(o => o.ValidateHandlers = false);
                services.AddTransient<ICommandHandler<StampTicket>, StampTicketHandler>();
            })
            .StartAsync();

        await host.Services.GetRequiredService<IMessageBus>().InvokeAsync(new TicketArrived("n3"));

        StampTicketHandler.Stamped.Should().Contain("n3");
        await host.StopAsync();
    }
}
