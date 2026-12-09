using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StartupApp;

namespace Koto.Application.Tests;

/// <summary>
/// Wiring mistakes stop the application with a message that says what to do — under the generic host at
/// start, without one at <c>ValidateKoto()</c> or the first dispatch — instead of failing one command at run
/// time, or worse, never failing at all.
/// </summary>
public class KotoStartupChecksTests
{
    private sealed class FakeUnitOfWork : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static readonly System.Reflection.Assembly App = typeof(GreetCommand).Assembly;

    /// <summary>A correctly wired host: logging, the greeter, transactions with a unit of work.</summary>
    private static IServiceCollection Wired(Action<KotoApplicationOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IGreeter, PoliteGreeter>();
        services.AddScoped<IUnitOfWork, FakeUnitOfWork>();
        services.AddKotoApplication(configure ?? (o => o.AddLoggingBehavior().AddTransactionBehavior()), App);
        return services;
    }

    // What the generic host does on start: run every hosted service.
    private static async Task StartHostAsync(IServiceCollection services)
    {
        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);
    }

    private static Action Validate(IServiceCollection services) =>
        () => services.BuildServiceProvider().ValidateKoto();

    [Fact]
    public async Task A_correctly_wired_application_passes_every_check()
    {
        var services = Wired();

        Validate(services).Should().NotThrow();
        await ((Func<Task>)(() => StartHostAsync(services))).Should().NotThrowAsync();
        var result = await services.BuildServiceProvider().CreateScope().ServiceProvider
            .GetRequiredService<ICqrsDispatcher>().SendAsync<string>(new GreetCommand("Ann"));
        result.IsSuccess.Should().BeTrue();
    }

    // ── IUnitOfWork ⇄ TransactionBehavior ──

    [Fact]
    public async Task The_host_refuses_to_start_when_transactions_are_on_and_no_unit_of_work_is_registered()
    {
        var services = Wired();
        services.RemoveAll<IUnitOfWork>();

        var act = () => StartHostAsync(services);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*AddTransactionBehavior()*")
            .WithMessage("*IUnitOfWork*")
            .WithMessage("*AddKotoEFCore*");
    }

    [Fact]
    public void A_registered_unit_of_work_without_the_transaction_behavior_is_refused()
    {
        var services = Wired(o => o.AddLoggingBehavior());

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*IUnitOfWork is registered*")
            .WithMessage("*nothing is committed*")
            .WithMessage("*AddTransactionBehavior()*")
            .WithMessage("*WithoutTransactions()*");
    }

    [Fact]
    public void Commands_may_run_without_transactions_when_the_host_says_so()
    {
        var services = Wired(o => o.AddLoggingBehavior().WithoutTransactions());

        Validate(services).Should().NotThrow();
    }

    // ── Without a generic host ──

    [Fact]
    public async Task Without_a_host_the_first_dispatch_reports_the_problem()
    {
        var services = Wired(o => o.AddLoggingBehavior());
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var act = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync<string>(new GreetCommand("Ann"));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddTransactionBehavior()*");
    }

    // ── Dependencies of handlers and behaviors ──

    [Fact]
    public void A_behavior_that_needs_logging_without_AddLogging_is_refused_at_start()
    {
        var services = Wired();
        services.RemoveAll(typeof(ILogger<>));

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(GreetCommand).FullName}*")
            .WithMessage("*ILogger*")
            .WithMessage("*services.AddLogging()*");
    }

    [Fact]
    public void A_handler_dependency_that_is_not_registered_is_refused_at_start()
    {
        var services = Wired();
        services.RemoveAll<IGreeter>();

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(GreetCommand).FullName}*")
            .WithMessage($"*{typeof(IGreeter).FullName}*");
    }

    [Fact]
    public void TimeProvider_is_registered_by_AddKotoApplication_and_a_registered_one_wins()
    {
        Wired().BuildServiceProvider().GetRequiredService<TimeProvider>().Should().BeSameAs(TimeProvider.System);

        var fixedClock = new FixedClock();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(fixedClock);
        services.AddKotoApplication(o => o.ValidateHandlers = false, typeof(Error).Assembly);

        services.BuildServiceProvider().GetRequiredService<TimeProvider>().Should().BeSameAs(fixedClock);
    }

    private sealed class FixedClock : TimeProvider;

    // ── Registration ──

    [Fact]
    public void The_hosted_check_is_registered_once_however_many_times_AddKotoApplication_is_called()
    {
        var services = Wired();
        services.AddKotoApplication(o => o.AddTransactionBehavior(), App);

        services.Count(d => d.ServiceType == typeof(IHostedService)).Should().Be(1);
    }

    [Fact]
    public void ValidateKoto_does_nothing_when_Koto_is_not_registered()
    {
        var act = () => new ServiceCollection().BuildServiceProvider().ValidateKoto();

        act.Should().NotThrow();
    }
}
