using AwesomeAssertions;
using FluentValidation;
using Koto.Application;
using Koto.Domain;
using Koto.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koto.Validation.Tests;

public class ServiceCollectionExtensionsTests
{
    private sealed record OrderedCmd(string Name) : ICommand<string>;

    private sealed class OrderedHandler : ICommandHandler<OrderedCmd, string>
    {
        public Task<AppResult<string>> HandleAsync(OrderedCmd cmd, CancellationToken ct = default) =>
            Task.FromResult(AppResult<string>.Success(cmd.Name));
    }

    private sealed class OrderedValidator : AbstractValidator<OrderedCmd>
    {
        public OrderedValidator() => RuleFor(x => x.Name).NotEmpty();
    }

    private sealed record LookupCmd(string Name) : ICommand;

    private sealed class LookupHandler : ICommandHandler<LookupCmd>
    {
        public Task<AppResult> HandleAsync(LookupCmd cmd, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
    }

    private sealed class LookupValidator : AbstractValidator<LookupCmd>
    {
        public LookupValidator(TimeProvider clock) => RuleFor(x => x.Name).Must(_ => clock.GetUtcNow().Year > 2000);
    }

    private sealed class RecordingUnitOfWork : IUnitOfWork
    {
        public List<string> Calls { get; } = [];
        public bool HasActiveTransaction { get; private set; }
        public Task BeginTransactionAsync(CancellationToken ct = default) { Calls.Add("begin"); HasActiveTransaction = true; return Task.CompletedTask; }
        public Task CommitAsync(CancellationToken ct = default) { Calls.Add("commit"); HasActiveTransaction = false; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct = default) { Calls.Add("rollback"); HasActiveTransaction = false; return Task.CompletedTask; }
    }

    private static readonly System.Reflection.Assembly TestAssembly = typeof(ServiceCollectionExtensionsTests).Assembly;

    private static IEnumerable<Type?> BehaviorRegistrations(IServiceCollection services) =>
        services.Where(d => d.ServiceType == typeof(IPipelineBehavior<,>)).Select(d => d.ImplementationType);

    [Fact]
    public void AddValidationBehavior_then_AddKotoValidation_registers_behavior_once_in_configured_order()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(
            o => { o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(); o.ValidateHandlers = false; },
            TestAssembly);
        services.AddKotoValidation(TestAssembly);

        BehaviorRegistrations(services).Should().Equal(
            typeof(LoggingBehavior<,>), typeof(ValidationBehavior<,>), typeof(TransactionBehavior<,>));
        services.Should().Contain(d => d.ServiceType == typeof(IValidator<OrderedCmd>));
    }

    // One road: the behavior's place is what AddKotoApplication says; AddKotoValidation only finds validators.
    [Fact]
    public void AddKotoValidation_registers_validators_and_no_behavior()
    {
        var services = new ServiceCollection();
        services.AddKotoValidation(TestAssembly);

        BehaviorRegistrations(services).Should().BeEmpty();
        services.Should().Contain(d => d.ServiceType == typeof(IValidator<OrderedCmd>));
    }

    // Validators keep no state: one instance serves every command (half the pipeline cost of a new one per call).
    // A validator that takes services (a DbContext for a uniqueness rule) gets one per scope.
    [Fact]
    public void A_validator_without_dependencies_is_a_singleton_and_one_with_dependencies_is_scoped()
    {
        var services = new ServiceCollection();
        services.AddKotoValidation(TestAssembly);

        services.Single(d => d.ServiceType == typeof(IValidator<OrderedCmd>)).Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.Single(d => d.ServiceType == typeof(IValidator<LookupCmd>)).Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public async Task Validation_failure_does_not_open_a_transaction_when_ordered_before_it()
    {
        var uow = new RecordingUnitOfWork();
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IUnitOfWork>(uow);
        services.AddKotoApplication(
            o => { o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(); o.ValidateHandlers = false; },
            TestAssembly);
        services.AddSingleton<IValidator<OrderedCmd>, OrderedValidator>();   // the test assembly also holds validators of plain types

        var dispatcher = services.BuildServiceProvider().GetRequiredService<ICqrsDispatcher>();
        var result = await dispatcher.SendAsync<string>(new OrderedCmd(""));

        result.IsFailure.Should().BeTrue();
        result.FirstError.Field.Should().Be("Name");
        uow.Calls.Should().BeEmpty();
    }

    [Fact]
    public void The_order_of_the_calls_does_not_move_the_behavior()
    {
        var services = new ServiceCollection();
        services.AddKotoValidation(TestAssembly);
        services.AddKotoApplication(
            o => { o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(); o.ValidateHandlers = false; },
            TestAssembly);

        BehaviorRegistrations(services).Should().Equal(
            typeof(LoggingBehavior<,>), typeof(ValidationBehavior<,>), typeof(TransactionBehavior<,>));
    }
}
