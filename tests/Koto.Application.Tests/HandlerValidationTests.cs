using System.Reflection;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests;

public class HandlerValidationTests
{
    private sealed record Orphan : ICommand<int>;

    private sealed record Twice(int X) : IQuery<int>;

    private sealed class TwiceHandlerA : IQueryHandler<Twice, int>
    {
        public Task<AppResult<int>> HandleAsync(Twice query, CancellationToken ct = default) =>
            Task.FromResult(AppResult<int>.Success(1));
    }

    private sealed class TwiceHandlerB : IQueryHandler<Twice, int>
    {
        public Task<AppResult<int>> HandleAsync(Twice query, CancellationToken ct = default) =>
            Task.FromResult(AppResult<int>.Success(2));
    }

    // The classic slip: the result wrapper goes into the type argument, although the handler adds it itself.
    private sealed record WrappedCommand : ICommand<Result<int>>;

    private sealed class WrappedCommandHandler : ICommandHandler<WrappedCommand, Result<int>>
    {
        public Task<AppResult<Result<int>>> HandleAsync(WrappedCommand command, CancellationToken ct = default) =>
            Task.FromResult(AppResult<Result<int>>.Success(Result<int>.Success(1)));
    }

    private sealed record WrappedQuery : IQuery<AppResult<string>>;

    private sealed class WrappedQueryHandler : IQueryHandler<WrappedQuery, AppResult<string>>
    {
        public Task<AppResult<AppResult<string>>> HandleAsync(WrappedQuery query, CancellationToken ct = default) =>
            Task.FromResult(AppResult<AppResult<string>>.Success(AppResult<string>.Success("x")));
    }

    // A query that may answer "nothing": AppResult never carries null, so the wiring is refused at start.
    private sealed record MaybeName(Guid Id) : IQuery<string?>;

    private sealed class MaybeNameHandler : IQueryHandler<MaybeName, string?>
    {
        public Task<AppResult<string?>> HandleAsync(MaybeName query, CancellationToken ct = default) =>
            Task.FromResult(AppResult<string?>.Success("x"));
    }

    private sealed record MaybeCount : IQuery<int?>;

    private sealed class MaybeCountHandler : IQueryHandler<MaybeCount, int?>
    {
        public Task<AppResult<int?>> HandleAsync(MaybeCount query, CancellationToken ct = default) =>
            Task.FromResult(AppResult<int?>.Success(1));
    }

    // Review 5, probe R5-4: a query that writes and commits by itself bypasses the one road.
    private sealed record SneakyQuery : IQuery<int>;

    private sealed class SneakyQueryHandler(IUnitOfWork unitOfWork) : IQueryHandler<SneakyQuery, int>
    {
        public async Task<AppResult<int>> HandleAsync(SneakyQuery query, CancellationToken ct = default)
        {
            await unitOfWork.CommitAsync(ct);
            return 1;
        }
    }

    // A unit of work of the service's own is the same road.
    private interface IParcelUnitOfWork : IUnitOfWork;

    private sealed record SneakyOwnQuery : IQuery<int>;

    private sealed class SneakyOwnQueryHandler(IParcelUnitOfWork unitOfWork) : IQueryHandler<SneakyOwnQuery, int>
    {
        public async Task<AppResult<int>> HandleAsync(SneakyOwnQuery query, CancellationToken ct = default)
        {
            await unitOfWork.CommitAsync(ct);
            return 1;
        }
    }

    // The query lives in a contracts project that is not scanned; the handler is what counts.
    private sealed class ParcelWeightHandler(IUnitOfWork unitOfWork) : IQueryHandler<ParcelContracts.ParcelWeightQuery, int>
    {
        public async Task<AppResult<int>> HandleAsync(ParcelContracts.ParcelWeightQuery query, CancellationToken ct = default)
        {
            await unitOfWork.CommitAsync(ct);
            return 1;
        }
    }

    // ADR-045: nothing commits after a query, so a refresh asked for there would never run.
    private sealed record StaleBoardQuery : IQuery<int>;

    private sealed class StaleBoardQueryHandler(IReadModels readModels) : IQueryHandler<StaleBoardQuery, int>
    {
        public Task<AppResult<int>> HandleAsync(StaleBoardQuery query, CancellationToken ct = default) =>
            Task.FromResult<AppResult<int>>(readModels is null ? 0 : 1);
    }

    // Lawful for this check: it looks at query handlers only.
    private sealed record Weigh : ICommand;

    private sealed class WeighHandler(IUnitOfWork unitOfWork) : ICommandHandler<Weigh>
    {
        public Task<AppResult> HandleAsync(Weigh command, CancellationToken ct = default) =>
            Task.FromResult(unitOfWork is null ? AppResult.Ok : AppResult.Ok);
    }

    private static readonly Assembly TestAssembly = typeof(HandlerValidationTests).Assembly;

    [Fact]
    public void Throws_when_a_command_declares_a_result_wrapper_as_its_result()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(WrappedCommand).FullName}: declares Result<Int32> as its result*")
            .WithMessage("*ICommand<Int32>*");
    }

    [Fact]
    public void Throws_when_a_query_declares_a_result_wrapper_as_its_result()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(WrappedQuery).FullName}: declares AppResult<String> as its result*")
            .WithMessage("*IQuery<String>*");
    }

    [Fact]
    public void Throws_when_command_has_no_handler()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(Orphan).FullName}: no handler*");
    }

    [Fact]
    public void Throws_when_query_has_two_handlers()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(Twice).FullName}: 2 handlers*")
            .WithMessage($"*{nameof(TwiceHandlerA)}*")
            .WithMessage("*ValidateHandlers*");
    }

    [Fact]
    public void Throws_when_a_query_declares_a_nullable_result()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(MaybeName).FullName}: declares a nullable result (String?)*")
            .WithMessage($"*{typeof(MaybeCount).FullName}: declares a nullable result (Int32?)*")
            .WithMessage("*not-found*");
    }

    [Fact]
    public void Validation_can_be_disabled()
    {
        var act = () => new ServiceCollection().AddKotoApplication(o => o.ValidateHandlers = false, TestAssembly);

        act.Should().NotThrow();
    }

    [Fact]
    public void Registers_scanned_assemblies_singleton_aggregating_calls()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(o => o.ValidateHandlers = false, TestAssembly);
        services.AddKotoApplication(o => o.ValidateHandlers = false, typeof(Error).Assembly);

        var assemblies = services.BuildServiceProvider().GetRequiredService<KotoApplicationAssemblies>();

        assemblies.Assemblies.Should().BeEquivalentTo([TestAssembly, typeof(Error).Assembly]);
    }

    [Fact]
    public void Calling_AddKotoApplication_twice_does_not_duplicate_behaviors_or_dispatcher()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(o => { o.AddLoggingBehavior(); o.ValidateHandlers = false; }, TestAssembly);
        services.AddKotoApplication(o => { o.AddLoggingBehavior(); o.ValidateHandlers = false; }, typeof(Error).Assembly);

        services.Count(d => d.ServiceType == typeof(IPipelineBehavior<,>) && d.ImplementationType == typeof(LoggingBehavior<,>)).Should().Be(1);
        services.Count(d => d.ServiceType == typeof(ICqrsDispatcher)).Should().Be(1);
    }

    [Fact]
    public void Throws_when_a_query_handler_takes_the_unit_of_work()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(SneakyQuery).FullName}: SneakyQueryHandler takes IUnitOfWork*a query that writes is a command*")
            .WithMessage($"*{typeof(SneakyOwnQuery).FullName}: SneakyOwnQueryHandler takes IParcelUnitOfWork*")
            .WithMessage("*ParcelContracts.ParcelWeightQuery: ParcelWeightHandler takes IUnitOfWork*")
            .Which.Message.Should().NotContain(nameof(WeighHandler));
    }

    [Fact]
    public void Throws_when_a_query_handler_asks_for_a_refresh_of_a_read_model()
    {
        var act = () => new ServiceCollection().AddKotoApplication(TestAssembly);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(StaleBoardQuery).FullName}: StaleBoardQueryHandler takes IReadModels*nothing commits after a query*");
    }
}
