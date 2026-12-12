using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.Http;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Koto.Messaging.Wolverine.Tests;

public interface IStampWallet
{
    string Name { get; }
}

public sealed class StampWalletClient(HttpClient http) : ServiceHttpClient(http), IStampWallet
{
    public string Name => "wallet";
}

public sealed record StampRequested(string Label) : IntegrationEvent;

public sealed record StampWithWallet(string Label, string Wallet) : ICommand;

public sealed class StampWithWalletHandler : ICommandHandler<StampWithWallet>
{
    public static readonly System.Collections.Concurrent.ConcurrentBag<string> Stamped = [];

    public Task<AppResult> HandleAsync(StampWithWallet command, CancellationToken ct = default)
    {
        Stamped.Add($"{command.Label}:{command.Wallet}");
        return Task.FromResult<AppResult>(Koto.Domain.Result.Ok);
    }
}

/// <summary>The consumer of a saga: a call to another system through a client of AddServiceHttpClient, then a command.</summary>
public sealed class StampConsumer(
    IStampWallet wallet, ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<StampRequested>> logger)
    : IntegrationEventConsumerBase<StampRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(StampRequested requested, CancellationToken ct) =>
        new(new StampWithWallet(requested.Label, wallet.Name));
}

/// <summary>
/// Owner decision 5.1: AddServiceHttpClient registers its interface with a factory, which Wolverine 6 refuses to inline;
/// a consumer that took the client failed on its first message (InvalidServiceLocationException) and went to the dead
/// letter queue past the retry policy. Koto lets Wolverine resolve those interfaces from the container, whatever the
/// order of the registrations.
/// </summary>
public class ServiceHttpClientInWolverineHandlerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_consumer_with_a_client_of_AddServiceHttpClient_handles_its_first_message(bool clientAfterWolverine)
    {
        var builder = Host.CreateDefaultBuilder();
        if (!clientAfterWolverine)
            builder.ConfigureServices(AddClient);
        builder.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(StampConsumer));
            opts.UseKotoInProcessMessaging();
        });
        if (clientAfterWolverine)
            builder.ConfigureServices(AddClient);
        builder.ConfigureServices(services =>
        {
            services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
            services.AddKotoApplication(o => o.ValidateHandlers = false);
            services.AddTransient<ICommandHandler<StampWithWallet>, StampWithWalletHandler>();
        });
        using var host = await builder.StartAsync();

        var label = $"first-{clientAfterWolverine}";
        await host.Services.GetRequiredService<IMessageBus>().InvokeAsync(new StampRequested(label) { OccurredAt = DateTimeOffset.UtcNow });

        StampWithWalletHandler.Stamped.Should().Contain($"{label}:wallet");
        await host.StopAsync();
    }

    private static void AddClient(IServiceCollection services) =>
        services.AddServiceHttpClient<IStampWallet, StampWalletClient>("wallet", "http://wallet.invalid");
}
