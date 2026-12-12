using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Koto.Testing.Integration.Tests;

public interface IOpaqueRates
{
    decimal Rate { get; }
}

public sealed class OpaqueRates : IOpaqueRates
{
    public decimal Rate => 1.5m;
}

public sealed record RateAsked(string Currency);

/// <summary>Takes a service the container builds with a factory: Wolverine 6 cannot generate its code.</summary>
public static class RateAskedHandler
{
    public static decimal Handle(RateAsked asked, IOpaqueRates rates) => rates.Rate;
}

public sealed record PingSent(string Text);

public static class PingSentHandler
{
    public static void Handle(PingSent ping)
    {
    }
}

/// <summary>
/// Owner decision 5.1: a Wolverine handler with a dependency Wolverine cannot generate code for fails on its first
/// message, not at start. The test host builds the code of every handler while it starts, so the test fails there.
/// </summary>
public class WolverineHandlersOnStartTests
{
    [Fact]
    public async Task Without_the_check_a_handler_Wolverine_cannot_build_lets_the_host_start()
    {
        using var host = await HostWith(typeof(RateAskedHandler), check: false).StartAsync();

        await host.StopAsync();
    }

    [Fact]
    public async Task The_test_host_does_not_start_when_the_code_of_a_handler_cannot_be_built()
    {
        var start = () => HostWith(typeof(RateAskedHandler), check: true).StartAsync();

        var failure = await start.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain(nameof(RateAsked)).And.Contain("first message");
    }

    [Fact]
    public async Task A_host_whose_handlers_build_starts_with_the_check()
    {
        using var host = await HostWith(typeof(PingSentHandler), check: true).StartAsync();

        await host.Services.GetRequiredService<IMessageBus>().InvokeAsync(new PingSent("hi"));
        await host.StopAsync();
    }

    private static IHostBuilder HostWith(Type handler, bool check)
    {
        var builder = Host.CreateDefaultBuilder();
        // Before UseWolverine on purpose: the check waits for the host to start, whatever the order.
        if (check)
            builder.ConfigureServices(services => services.CompileWolverineHandlersOnStart());
        return builder
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery().IncludeType(handler))
            .ConfigureServices(services => services.AddScoped<IOpaqueRates>(_ => new OpaqueRates()));
    }
}
