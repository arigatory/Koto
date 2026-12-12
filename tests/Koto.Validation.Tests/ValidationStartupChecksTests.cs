using AwesomeAssertions;
using Koto.Application;
using Koto.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MisplacedValidator;
using StartupApp;

namespace Koto.Validation.Tests;

/// <summary>A validator that would never run stops the application at start instead of being silently ignored.</summary>
public class ValidationStartupChecksTests
{
    private static readonly System.Reflection.Assembly App = typeof(GreetCommand).Assembly;

    private static IServiceCollection Host(Action<KotoApplicationOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IGreeter, PoliteGreeter>();
        services.AddKotoApplication(configure, App);
        return services;
    }

    private static Action Validate(IServiceCollection services) =>
        () => services.BuildServiceProvider().ValidateKoto();

    [Fact]
    public void Validators_of_commands_and_their_parts_pass()
    {
        var services = Host(o => o.AddLoggingBehavior().AddValidationBehavior());
        services.AddKotoValidation(App);

        Validate(services).Should().NotThrow();
    }

    [Fact]
    public void Validators_without_the_validation_behavior_are_refused()
    {
        var services = Host(o => o.AddLoggingBehavior());
        services.AddKotoValidation(App);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(GreetValidator)}*")
            .WithMessage("*never run*")
            .WithMessage("*AddValidationBehavior()*");
    }

    [Fact]
    public void A_validator_of_a_type_that_is_not_a_command_or_query_is_refused()
    {
        var services = Host(o => o.AddLoggingBehavior().AddValidationBehavior());
        services.AddKotoValidation(App, typeof(CancelRequest).Assembly);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(CancelRequestValidator).FullName} validates {typeof(CancelRequest).FullName}*")
            .WithMessage("*not a command or a query*")
            .WithMessage($"*AbstractValidator<YourCommand>*");
    }

    private sealed class FakeUnitOfWork : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void Validation_inside_the_transaction_is_refused()
    {
        var services = Host(o => o.AddLoggingBehavior().AddTransactionBehavior().AddValidationBehavior());
        services.AddScoped<IUnitOfWork, FakeUnitOfWork>();
        services.AddKotoValidation(App);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*ValidationBehavior*TransactionBehavior*")
            .WithMessage("*o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior()*");
    }

    [Fact]
    public void Validation_added_by_a_later_AddKotoApplication_call_lands_inside_the_transaction_and_is_refused()
    {
        var services = Host(o => o.AddLoggingBehavior().AddTransactionBehavior());
        services.AddScoped<IUnitOfWork, FakeUnitOfWork>();
        services.AddKotoApplication(o => o.AddValidationBehavior(), App);
        services.AddKotoValidation(App);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*ValidationBehavior*TransactionBehavior*");
    }

    [Fact]
    public void Logging_inside_validation_is_refused()
    {
        var services = Host(o => o.AddValidationBehavior().AddLoggingBehavior());
        services.AddKotoValidation(App);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*LoggingBehavior*ValidationBehavior*");
    }

    [Fact]
    public async Task The_validation_behavior_runs_where_AddKotoApplication_put_it()
    {
        var services = Host(o => o.AddLoggingBehavior().AddValidationBehavior());
        services.AddKotoValidation(App);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync<string>(new GreetCommand(""));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Code.Should().Be("validation.not-empty.failed");
        result.FirstError.Field.Should().Be("Name");
    }
}
