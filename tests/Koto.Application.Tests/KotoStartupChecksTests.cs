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
            .WithMessage("*the behavior is what commits a command*");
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

    // ── Projections of read models (ADR-045) ──

    [Fact]
    public void A_projection_of_a_scanned_assembly_is_registered_as_itself()
    {
        using var provider = Wired().BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetService<GreetingsProjection>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IReadModels>().Should().NotBeNull();
    }

    [Fact]
    public void A_projection_whose_dependency_is_not_registered_is_refused_at_start()
    {
        var services = Wired();
        services.RemoveAll<IGreeter>();

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(GreetingsProjection).FullName}: *needs {typeof(IGreeter).FullName}*");
    }

    /// <summary>What a request carries (the user); outside a request there is none.</summary>
    private sealed class RequestState
    {
        public string? User { get; set; }
    }

    /// <summary>Like <c>HttpCurrentUser(IHttpContextAccessor a)</c> reading <c>a.HttpContext!.User</c> in its constructor.</summary>
    private sealed class RequestGreeter(RequestState state) : IGreeter
    {
        public static int Built;
        private readonly string _user = state.User!.ToUpperInvariant();

        public RequestGreeter(RequestState state, bool counted) : this(state) => Interlocked.Increment(ref Built);

        public string Greet(string name) => $"{_user} greets {name}";
    }

    [Fact]
    public async Task A_dependency_that_needs_the_request_is_checked_without_being_built()
    {
        var services = Wired();
        services.RemoveAll<IGreeter>();
        services.AddScoped<RequestState>();
        services.AddScoped<IGreeter>(sp => new RequestGreeter(sp.GetRequiredService<RequestState>(), counted: true));
        RequestGreeter.Built = 0;

        Validate(services).Should().NotThrow();
        await ((Func<Task>)(() => StartHostAsync(services))).Should().NotThrowAsync();
        RequestGreeter.Built.Should().Be(0, "the start-up check looks at constructors, it does not call them");
    }

    [Fact]
    public void A_handler_is_not_built_by_the_start_up_check()
    {
        var services = Wired();
        services.RemoveAll<IGreeter>();
        services.AddScoped<RequestState>();
        services.AddScoped<IGreeter, NullUserGreeter>();

        Validate(services).Should().NotThrow();
    }

    private sealed class NullUserGreeter(RequestState state) : IGreeter
    {
        private readonly int _length = state.User!.Length;

        public string Greet(string name) => $"{_length} {name}";
    }

    private interface ITranslator;

    private sealed class TranslatingGreeter(ITranslator translator) : IGreeter
    {
        public string Greet(string name) => $"{translator} {name}";
    }

    [Fact]
    public void A_missing_dependency_of_a_dependency_is_refused_at_start()
    {
        var services = Wired();
        services.RemoveAll<IGreeter>();
        services.AddScoped<IGreeter, TranslatingGreeter>();

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(GreetCommand).FullName}*")
            .WithMessage($"*{nameof(TranslatingGreeter)}*")
            .WithMessage($"*{typeof(ITranslator).FullName}*");
    }

    private sealed class CountingCheck : IKotoStartupCheck
    {
        public int Runs;

        public IEnumerable<string> FindProblems(KotoStartupContext context)
        {
            Interlocked.Increment(ref Runs);
            yield return "always wrong";
        }
    }

    [Fact]
    public async Task A_failed_check_is_remembered_and_not_run_again_on_every_dispatch()
    {
        var check = new CountingCheck();
        var services = Wired();
        services.AddSingleton<IKotoStartupCheck>(check);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();

        for (var i = 0; i < 3; i++)
        {
            var act = () => dispatcher.SendAsync<string>(new GreetCommand("Ann"));
            (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*always wrong*");
        }

        check.Runs.Should().Be(1);
    }

    // ── Order of the behaviors ──

    [Fact]
    public void Logging_inside_the_transaction_is_refused()
    {
        var services = Wired(o => o.AddTransactionBehavior().AddLoggingBehavior());

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*LoggingBehavior*TransactionBehavior*")
            .WithMessage("*o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior()*");
    }

    [Fact]
    public void The_order_is_checked_across_several_AddKotoApplication_calls()
    {
        var services = Wired(o => o.AddTransactionBehavior());
        services.AddKotoApplication(o => o.AddLoggingBehavior(), App);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*LoggingBehavior*TransactionBehavior*");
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

    // ── Domain events (ADR-040) ──

    // Loaded by name: a type of the fixture used here would make the test assembly reference it, and every test that
    // scans the test assembly would then check the fixture's deliberately unhandled events too.
    private static readonly System.Reflection.Assembly EventRules = System.Reflection.Assembly.Load("EventRules");

    [Fact]
    public void Domain_events_without_a_handler_or_with_a_handler_and_the_mark_stop_the_start()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(EventRules);

        var thrown = Validate(services).Should().Throw<InvalidOperationException>().Which.Message;

        thrown.Should().Contain("domain event EventRules.ParcelLost has no handler")
            .And.Contain("IDomainEventHandler<ParcelLost>")
            .And.Contain("[NoHandler]");
        thrown.Should().Contain("domain event EventRules.ParcelWeighed is marked [NoHandler] but has a handler");
        thrown.Should().NotContain("EventRules.ParcelShipped has no handler").And.NotContain("ParcelLabelled");
        // Owner's decisions 1 and 2 of round 3: the mark is inherited; the domain is what the handlers mention.
        thrown.Should().NotContain("LedgerOpened", "it inherits [NoHandler] from its base type");
        thrown.Should().Contain("domain event EventRules.LedgerClosed inherits [NoHandler] from EventRules.LedgerEvent but has a handler")
            .And.Contain("derive it from DomainEvent");
        thrown.Should().Contain("domain event EventRules.Domain.ShelfEmptied has no handler",
            "a handler works with Shelf, so its assembly is a domain of the service");
        thrown.Should().NotContain("RackMoved", "a type of another context that no handler or repository mentions is not checked");
    }

    [Fact]
    public void A_handler_of_a_base_event_type_or_an_interface_stops_the_start()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(EventRules);

        var thrown = Validate(services).Should().Throw<InvalidOperationException>().Which.Message;

        // Owner's decision A3: Koto finds the handlers of an event by its exact type, so these would never run.
        thrown.Should().Contain("EventRules.AuditEveryLedgerEvent handles EventRules.LedgerEvent, an abstract event")
            .And.Contain("EventRules.AuditEveryEvent handles Koto.Domain.DomainEvent, an abstract event")
            .And.Contain("EventRules.AuditAnyEvent handles Koto.Domain.IDomainEvent, an interface")
            .And.Contain("handle each concrete event");
    }

    [Fact]
    public void A_handler_of_an_event_that_other_events_derive_from_stops_the_start()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(EventRules);

        var thrown = Validate(services).Should().Throw<InvalidOperationException>().Which.Message;
        var lines = thrown.Split('\n');

        lines.Should().ContainSingle(l => l.Contains("EventRules.OnAnyParcelEvent handles"))
            .Which.Should().Contain("EventRules.OnAnyParcelEvent handles EventRules.ParcelEvent")
            .And.Contain("EventRules.ParcelDelivered, EventRules.ParcelMisplaced, EventRules.ParcelMoved, " +
                         "EventRules.ParcelTagged<TTag> derive from it")
            .And.Contain("make ParcelEvent abstract")
            .And.Contain("if ParcelEvent is raised itself, give both an abstract base")
            .And.Contain("handle each concrete event")
            .And.Contain("a service");
        lines.Should().ContainSingle(l => l.Contains("EventRules.OnParcelMoved handles"))
            .Which.Should().Contain("EventRules.ParcelDelivered derives from it");
        // The derived events are searched in every domain assembly, not only the handler's.
        lines.Should().ContainSingle(l => l.Contains("EventRules.OnShelfEvent handles"))
            .Which.Should().Contain("EventRules.Domain.ShelfDusted derives from it");
        lines.Should().ContainSingle(l => l.Contains("EventRules.OnMeasuredInt handles"))
            .Which.Should().Contain("handles EventRules.Measured<System.Int32>, and EventRules.MeasuredTwice<TUnit> derives from it")
            .And.Contain("make Measured abstract")
            .And.NotContain("MeasuredByName");
        // Lawful: a leaf handler, a [NoHandler] base without a handler, an abstract base with handlers of its leaves.
        thrown.Should().NotContain("OnParcelDelivered").And.NotContain("Seal").And.NotContain("Crate");
    }

    // Registered by hand and never scanned: generic, so scanning this assembly does not pick it up.
    private sealed class RegisteredByHand<TEvent> : IDomainEventHandler<TEvent>
        where TEvent : IDomainEvent
    {
        public Task<AppResult> HandleAsync(TEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
    }

    [Fact]
    public void A_handler_registered_by_hand_is_held_to_the_same_rule()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(EventRules);
        foreach (var name in new[] { "EventRules.CrateEvent", "EventRules.ParcelMoved" })
        {
            var handled = EventRules.GetType(name, throwOnError: true)!;
            services.AddTransient(
                typeof(IDomainEventHandler<>).MakeGenericType(handled), typeof(RegisteredByHand<>).MakeGenericType(handled));
        }

        var lines = Validate(services).Should().Throw<InvalidOperationException>().Which.Message.Split('\n');

        lines.Should().ContainSingle(l => l.Contains("RegisteredByHand<EventRules.CrateEvent> handles"))
            .Which.Should().Contain("an abstract event");
        lines.Should().ContainSingle(l => l.Contains("RegisteredByHand<EventRules.ParcelMoved> handles"))
            .Which.Should().Contain("EventRules.ParcelDelivered derives from it");
    }

    [Fact]
    public void A_domain_event_handler_is_not_contravariant()
    {
        // The compiler must not promise what the dispatcher does not do: a handler of DomainEvent is no handler of an event.
        typeof(IDomainEventHandler<>).GetGenericArguments()[0].GenericParameterAttributes
            .HasFlag(System.Reflection.GenericParameterAttributes.Contravariant).Should().BeFalse();
    }

    [Fact]
    public void A_dependency_of_a_domain_event_handler_that_is_not_registered_stops_the_start()
    {
        var services = new ServiceCollection();
        services.AddKotoApplication(EventRules);

        Validate(services).Should().Throw<InvalidOperationException>()
            .WithMessage("*EventRules.CallTheCourier*EventRules.ICourier*not registered*");
    }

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
