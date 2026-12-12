using AwesomeAssertions;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Koto.Messaging.Wolverine.Tests;

// runtime B7: without AddPostgresProcessedMessageStore the in-memory store worked in production silently.
public sealed class ProcessedMessageStoreStartupCheckTests
{
    private sealed class DurableStore : IProcessedMessageStore
    {
        public TimeSpan ClaimTimeout => TimeSpan.FromMinutes(1);
        public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            Task.FromResult(MessageClaim.Claimed);
        public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TryCompleteInTransactionAsync(string consumer, Guid messageId, Guid holder,
            System.Data.Common.DbTransaction transaction, CancellationToken ct = default) => Task.FromResult(false);
        public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static async Task<Exception?> Start(string environment, Action<IServiceCollection> configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        configure(builder.Services);
        using var host = builder.Build();
        try
        {
            await host.StartAsync();
            await host.StopAsync();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public sealed record StockReserved : Koto.Application.IntegrationEvent;

    public sealed record ReserveStock : Koto.Application.ICommand;

    public sealed class StockReservedConsumer(
        Koto.Application.ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<StockReserved>> log)
        : IntegrationEventConsumerBase<StockReserved>(dispatcher, store, log)
    {
        protected override ValueTask<Koto.Application.ICommandBase> ToCommandAsync(StockReserved @event, CancellationToken ct) => new(new ReserveStock());
    }

    public sealed record PingSent(string Text);

    public static class PingSentHandler
    {
        public static void Handle(PingSent message) { }
    }

    // A Wolverine host whose handlers are exactly the given types.
    private static Task<Exception?> StartWolverine(string environment, Type handler, Action<IServiceCollection> configure) =>
        Start(environment, services =>
        {
            services.AddWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(handler);
            });
            configure(services);
        });

    [Fact]
    public async Task The_in_memory_store_outside_development_stops_a_host_with_consumers()
    {
        var error = await StartWolverine(Environments.Production, typeof(StockReservedConsumer), s => s.AddKotoWolverine());

        error.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("StockReservedConsumer").And.Contain("AddPostgresProcessedMessageStore")
            .And.Contain("Production");
    }

    // rereview-runtime N9: a publisher without a single consumer had to create the table or set the flag.
    [Fact]
    public async Task A_service_without_consumers_needs_no_durable_store()
    {
        (await StartWolverine(Environments.Production, typeof(PingSentHandler), s => s.AddKotoWolverine())).Should().BeNull();
    }

    [Fact]
    public async Task The_in_memory_store_is_fine_in_development()
    {
        (await StartWolverine(Environments.Development, typeof(StockReservedConsumer), s => s.AddKotoWolverine()))
            .Should().BeNull();
    }

    [Fact]
    public async Task The_in_memory_store_outside_development_is_an_explicit_choice()
    {
        (await StartWolverine(Environments.Production, typeof(StockReservedConsumer),
            s => s.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true))).Should().BeNull();
    }

    [Fact]
    public async Task A_durable_store_passes()
    {
        (await StartWolverine(Environments.Production, typeof(StockReservedConsumer), s =>
        {
            s.AddKotoWolverine();
            s.AddSingleton<IProcessedMessageStore, DurableStore>();
        })).Should().BeNull();
    }
}
