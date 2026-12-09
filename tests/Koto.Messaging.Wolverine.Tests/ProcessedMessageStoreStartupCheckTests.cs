using AwesomeAssertions;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Messaging.Wolverine.Tests;

// runtime B7: without AddPostgresProcessedMessageStore the in-memory store worked in production silently.
public sealed class ProcessedMessageStoreStartupCheckTests
{
    private sealed class DurableStore : IProcessedMessageStore
    {
        public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, CancellationToken ct = default) =>
            Task.FromResult(MessageClaim.Claimed);
        public Task CompleteAsync(string consumer, Guid messageId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(string consumer, Guid messageId, CancellationToken ct = default) => Task.CompletedTask;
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

    [Fact]
    public async Task The_in_memory_store_outside_development_stops_the_host()
    {
        var error = await Start(Environments.Production, s => s.AddKotoWolverine());

        error.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("AddPostgresProcessedMessageStore").And.Contain("Production");
    }

    [Fact]
    public async Task The_in_memory_store_is_fine_in_development()
    {
        (await Start(Environments.Development, s => s.AddKotoWolverine())).Should().BeNull();
    }

    [Fact]
    public async Task The_in_memory_store_outside_development_is_an_explicit_choice()
    {
        (await Start(Environments.Production, s => s.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true)))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_durable_store_passes()
    {
        (await Start(Environments.Production, s =>
        {
            s.AddKotoWolverine();
            s.AddSingleton<IProcessedMessageStore, DurableStore>();
        })).Should().BeNull();
    }
}
