using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Application.Tests;

/// <summary>
/// AddTransactionBehavior() without an IUnitOfWork used to surface on the first command, as a container
/// error. The host now refuses to start and says what to register.
/// </summary>
public class TransactionBehaviorStartupCheckTests
{
    private sealed class FakeUnitOfWork : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static IServiceCollection WithTransactions() =>
        new ServiceCollection().AddKotoApplication(
            o => { o.ValidateHandlers = false; o.AddLoggingBehavior().AddTransactionBehavior(); },
            typeof(Error).Assembly);

    // What the generic host does on start: run every hosted service.
    private static async Task StartHostAsync(IServiceCollection services)
    {
        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_host_refuses_to_start_when_transactions_are_on_and_no_unit_of_work_is_registered()
    {
        var act = () => StartHostAsync(WithTransactions());

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*AddTransactionBehavior()*")
            .WithMessage("*IUnitOfWork*")
            .WithMessage("*AddKotoEFCore*");
    }

    [Fact]
    public async Task The_host_starts_when_a_unit_of_work_is_registered_even_after_AddKotoApplication()
    {
        var services = WithTransactions();
        services.AddScoped<IUnitOfWork, FakeUnitOfWork>();

        var act = () => StartHostAsync(services);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Nothing_is_checked_when_transactions_are_not_enabled()
    {
        var services = new ServiceCollection().AddKotoApplication(
            o => { o.ValidateHandlers = false; o.AddLoggingBehavior(); }, typeof(Error).Assembly);

        services.Should().NotContain(d => d.ServiceType == typeof(IHostedService));
        await ((Func<Task>)(() => StartHostAsync(services))).Should().NotThrowAsync();
    }

    [Fact]
    public void The_check_is_registered_once_however_many_times_AddKotoApplication_is_called()
    {
        var services = WithTransactions();
        services.AddKotoApplication(
            o => { o.ValidateHandlers = false; o.AddTransactionBehavior(); }, typeof(TransactionBehaviorStartupCheckTests).Assembly);

        services.Count(d => d.ServiceType == typeof(IHostedService)).Should().Be(1);
    }
}
