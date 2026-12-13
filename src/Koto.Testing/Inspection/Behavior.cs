using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Koto.Application;
using Koto.Domain;

namespace Koto.Testing.Inspection;

/// <summary>What a domain operation can refuse with and what it raises, in the order the code reaches them.</summary>
internal sealed record OperationFacts(IReadOnlyList<Type> Refusals, IReadOnlyList<Type> Events);

/// <summary>
/// One possible answer of a use case: an error (or a FluentValidation rule that has no error type), the request
/// field it is bound to, and where it comes from — <c>validator</c>, <c>handler</c> or an operation such as <c>Order.Cancel</c>.
/// <see cref="Cause"/> is set when the handler answers a fuller, enriched form of the error the operation refused with.
/// </summary>
internal sealed record Answer(Type? Error, string? Rule, string? Field, string Origin, Type? Cause = null);

/// <summary>
/// What a command or query does: the request fields binding requires (<see cref="Required"/>), the operations it
/// calls, its possible answers, the events it causes, the read models its handler asks to refresh
/// (<see cref="Refreshed"/>: their projections) and what the handlers of its events do in the same transaction.
/// </summary>
internal sealed record UseCaseFacts(
    IReadOnlyList<string> Required,
    IReadOnlyList<string> Calls,
    IReadOnlyList<Answer> Answers,
    IReadOnlyList<Type> Events,
    IReadOnlyList<Type> Published,
    IReadOnlyList<Type> Enriched,
    IReadOnlyList<Reaction> Reactions,
    IReadOnlyList<Type> Refreshed);

/// <summary>
/// A handler of a domain event at <see cref="Depth"/> of a command's chain: the operations it calls, the aggregates
/// they change, the events they raise (<see cref="Loops"/>: already on the chain), what it publishes and the read
/// models it asks to refresh (<see cref="Refreshed"/>: their projections).
/// </summary>
internal sealed record Reaction(
    Type Event, Type Handler, int Depth, IReadOnlyList<MethodBase> Calls, IReadOnlyList<Type> Events, IReadOnlyList<Type> Loops,
    IReadOnlyList<Type> Published, IReadOnlyList<Type> Refreshed);

/// <summary>
/// Reads the behaviour of a domain and its use cases from compiled code: which errors each operation constructs,
/// which events it raises, which operations each handler calls. Calls through an interface (a repository, a
/// service) have no body here and are not followed; everything in the given assemblies is.
/// </summary>
internal sealed class Behavior
{
    private const string ErrorEnrichment = "Koto.Application.ErrorEnrichment";
    private const string KotoValidation = "Koto.Validation";
    private const string FluentValidatorRules = "FluentValidation.DefaultValidatorExtensions";
    private const string FluentValidator = "FluentValidation.AbstractValidator`1";
    // ADR-040's contract, found by name: the map does not need the version of Koto.Application that declares it.
    private const string DomainEventHandler = "Koto.Application.IDomainEventHandler`1";

    private const string ReadModels = "Koto.Application.IReadModels";
    // Owner's decision A1 of round 4: the endpoints that send a command, and the mappers that answer an outcome.
    private const string Endpoints = "Koto.Api.FastEndpoints.Endpoints.";
    private const string AspNetCore = "Koto.Api.AspNetCore.";
    private static readonly string[] Mappers = ["ToHttpResult", "ToHttpResultAsync", "ToActionResult", "ToActionResultAsync"];

    private readonly HashSet<Assembly> _own;
    private readonly HashSet<Type> _modelTypes;
    private readonly Dictionary<MethodBase, OperationFacts?> _operations = [];
    private List<(Type Command, MethodBase Step, bool Before)>? _endpointSteps;
    private List<(Type Outcome, MethodBase Answer)>? _mappedAnswers;

    public Behavior(IEnumerable<Assembly> assemblies)
    {
        _own = [.. assemblies];
        Types = [.. _own.SelectMany(AssemblyScanning.GetLoadableTypes)];
        var domain = Types.Where(type => Types.Where(IsAggregate).Any(aggregate => aggregate.Assembly == type.Assembly)).ToArray();
        var handedIn = domain.Where(IsAggregate).SelectMany(Operations)
            .SelectMany(operation => operation.GetParameters()).Select(parameter => parameter.ParameterType).ToHashSet();
        Services = [.. domain.Where(type => IsService(type) && (Operations(type).Any() || Conditions(type).Any() || handedIn.Contains(type)))
            .OrderBy(type => type.Name, StringComparer.Ordinal)];
        Entities = [.. domain.Where(type => !type.IsAbstract && !IsAggregate(type) && DerivesFrom(type, typeof(Entity<>)))
            .OrderBy(type => type.Name, StringComparer.Ordinal)];
        _modelTypes = [.. Types.Where(type => IsAggregate(type) || IsValueObject(type)).Concat(Services).Concat(Entities)];
    }

    /// <summary>
    /// The domain services and facts: the other public types of an assembly that holds aggregates, with rules of
    /// their own or handed to an operation — a rule over two aggregates, a fact from outside.
    /// </summary>
    public IReadOnlyList<Type> Services { get; }

    /// <summary>The entities that live inside aggregates.</summary>
    public IReadOnlyList<Type> Entities { get; }

    /// <summary>Every loadable type of the assemblies.</summary>
    public IReadOnlyList<Type> Types { get; }

    // ── What counts as what ────────────────────────────────────────────────────

    public static bool IsAggregate(Type type) =>
        !type.IsAbstract && (DerivesFrom(type, typeof(AggregateRoot<>)) || IsEventSourced(type));

    public static bool IsEventSourced(Type type) => DerivesFrom(type, typeof(EventSourcedAggregateRoot<>));

    // A value object either derives from ValueObject or is built only through a factory that can refuse.
    public static bool IsValueObject(Type type) =>
        !type.IsAbstract
        && (typeof(ValueObject).IsAssignableFrom(type)
            || (!DerivesFrom(type, typeof(Entity<>)) && !typeof(Error).IsAssignableFrom(type) && Factories(type).Any()));

    private static bool IsService(Type type) =>
        type is { IsPublic: true, IsInterface: false, IsEnum: false }
        && (!type.IsAbstract || type.IsSealed)   // a static class is abstract and sealed
        && !typeof(Delegate).IsAssignableFrom(type) && !IsCompilerGenerated(type)
        && !IsAggregate(type) && !IsValueObject(type) && !typeof(Error).IsAssignableFrom(type) && !typeof(Outcome).IsAssignableFrom(type)
        && !typeof(IDomainEvent).IsAssignableFrom(type) && !DerivesFrom(type, typeof(StronglyTypedId<>)) && !DerivesFrom(type, typeof(Entity<>))
        && !IsApplication(type);

    // A handler, a request, a validator, a repository: the application layer, even when it shares an assembly with the domain.
    private static bool IsApplication(Type type)
    {
        var application = typeof(ICommandBase).Assembly;
        return type.GetInterfaces().Any(contract => contract.Assembly == application)
               || ValidatedRequest(type) is not null
               || Operations(type).Any(method => method.ReturnType.Assembly == application
                                                 || method.ReturnType.GetGenericArguments().Any(argument => argument.Assembly == application));
    }

    public static bool IsError(Type? type) =>
        type is { IsAbstract: false } && typeof(Error).IsAssignableFrom(type) && type != typeof(EnrichedError);

    public static IEnumerable<MethodInfo> Factories(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(Result<>).MakeGenericType(type))
            .OrderBy(method => method.MetadataToken);

    /// <summary>
    /// The public methods a type declares itself (no accessors, overrides or compiler-generated members); a method
    /// that only builds an error (<c>BasketErrors.Closed()</c>) is no rule.
    /// </summary>
    public static IEnumerable<MethodInfo> Operations(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName && !IsCompilerGenerated(method)
                             && method.GetBaseDefinition().DeclaringType == type && !typeof(Error).IsAssignableFrom(method.ReturnType))
            .OrderBy(method => method.MetadataToken);

    /// <summary>The conditions a type answers: its public computed <c>bool</c> properties (<c>HasUnpaidFines</c>).</summary>
    public static IEnumerable<PropertyInfo> Conditions(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            // The getter of an auto-property is compiler-generated: that is data, not a condition.
            .Where(property => property.PropertyType == typeof(bool) && property.GetMethod is { } getter && !IsCompilerGenerated(getter))
            .OrderBy(property => property.MetadataToken);

    public static bool DerivesFrom(Type type, Type openGenericBase)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == openGenericBase)
                return true;
        }

        return false;
    }

    public static bool IsCompilerGenerated(MemberInfo member) =>
        member.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) || member.Name.Contains('<', StringComparison.Ordinal);

    /// <summary>A public method of an aggregate or a value object of this domain: a rule the map lists.</summary>
    public bool IsOperation(MethodBase method) =>
        method is MethodInfo { IsPublic: true, IsSpecialName: false } info
        && info.DeclaringType is { } owner
        && _modelTypes.Contains(owner.IsConstructedGenericType ? owner.GetGenericTypeDefinition() : owner)
        && !IsCompilerGenerated(info);

    /// <summary>How an operation is named in the map: <c>Order.Cancel</c>.</summary>
    public static string NameOf(MethodBase operation) => $"{operation.DeclaringType!.Name}.{operation.Name}";

    // ── Operations ─────────────────────────────────────────────────────────────

    /// <summary>What <paramref name="operation"/> refuses with and raises, following everything it calls in these assemblies.</summary>
    public OperationFacts Of(MethodBase operation)
    {
        operation = MethodBodies.Definition(operation);
        if (_operations.TryGetValue(operation, out var known))
            return known ?? new OperationFacts([], []);   // a cycle: the caller already collects it

        _operations[operation] = null;
        var trail = new Trail(NameOf(operation));
        Trace(operation, trail, [operation]);
        var facts = new OperationFacts(
            [.. trail.Groups.SelectMany(group => group.Errors).Distinct()],
            [.. trail.Events.Distinct()]);
        _operations[operation] = facts;
        return facts;
    }

    // ── Use cases ──────────────────────────────────────────────────────────────

    /// <summary>The handlers of <paramref name="request"/> and the methods that implement it.</summary>
    public IEnumerable<(Type Handler, MethodInfo Handle)> HandlersOf(Type request) =>
        from type in Types
        where type is { IsAbstract: false, IsInterface: false }
        from contract in type.GetInterfaces()
        where contract.IsGenericType && IsHandlerContract(contract.GetGenericTypeDefinition())
              && contract.GetGenericArguments()[0] == request
        select (type, type.GetInterfaceMap(contract).TargetMethods[0]);

    /// <summary>Every handler of these assemblies, with its request.</summary>
    public IEnumerable<(Type Handler, Type Request, MethodInfo Handle)> Handlers() =>
        from type in Types
        where type is { IsAbstract: false, IsInterface: false }
        from contract in type.GetInterfaces()
        where contract.IsGenericType && IsHandlerContract(contract.GetGenericTypeDefinition())
        select (type, contract.GetGenericArguments()[0], type.GetInterfaceMap(contract).TargetMethods[0]);

    private static bool IsHandlerContract(Type definition) =>
        definition == typeof(ICommandHandler<>) || definition == typeof(ICommandHandler<,>) || definition == typeof(IQueryHandler<,>);

    /// <summary>
    /// What <paramref name="request"/> may answer, in the order a request meets them: the binding of a command (a
    /// field it must carry), its validators, then its handler in the order of the code.
    /// </summary>
    public UseCaseFacts UseCase(Type request)
    {
        var required = typeof(ICommandBase).IsAssignableFrom(request) ? RequiredByBinding(request) : [];
        var trail = new Trail("handler");

        foreach (var validator in Types.Where(type => !type.IsAbstract && ValidatedRequest(type) == request))
        {
            foreach (var constructor in validator.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                TraceValidator(constructor, request, trail, [constructor]);
        }

        foreach (var (_, handle) in HandlersOf(request))
            Trace(handle, trail, [handle]);
        List<Type> raised = [.. trail.Events.Distinct()];
        var reactions = new List<Reaction>();
        React(raised, [], reactions, trail);

        // The endpoint's check refuses before the command; its answer to an outcome comes after the handler's refusals.
        var before = new Trail("endpoint");
        var after = new Trail("endpoint");
        foreach (var (step, isBefore) in EndpointStepsOf(request))
            Trace(step, isBefore ? before : after, [step]);

        var answers = new List<Answer>();
        foreach (var group in before.Groups.Concat(trail.Groups).Concat(after.Groups))
        {
            if (group.Rule is not null)
                answers.Add(new Answer(null, group.Rule, group.Field, group.Origin));
            foreach (var error in group.Errors)
            {
                // Binding has answered a missing field before the validator could.
                if (error == typeof(Errors.General.ValueIsRequired) && group.Field is { } field && required.Contains(field))
                    continue;
                answers.Add(new Answer(error, null, group.Field, group.Origin));
            }
        }

        return new UseCaseFacts(
            required,
            [.. trail.Calls.Select(NameOf).Distinct()],
            [.. Enrich(Once(answers))],
            raised,
            [.. trail.Published.Distinct()],
            [.. trail.Enriched.Distinct()],
            reactions,
            [.. trail.Refreshed.Distinct()]);
    }

    /// <summary>The concrete outcomes of <paramref name="outcome"/>: the types derived from it in its assembly, by name.</summary>
    public static IReadOnlyList<Type> OutcomesOf(Type outcome) =>
        [.. AssemblyScanning.GetLoadableTypes(outcome.Assembly)
            .Where(type => !type.IsAbstract && outcome.IsAssignableFrom(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal)];

    // The steps of the endpoints that send this command (CheckAsync before it, Answer after it), and the answers handed
    // to ToHttpResult / ToActionResult for its outcome.
    private IEnumerable<(MethodBase Step, bool Before)> EndpointStepsOf(Type request)
    {
        _endpointSteps ??= [.. EndpointSteps()];
        _mappedAnswers ??= [.. MappedAnswers()];
        foreach (var (command, step, before) in _endpointSteps)
        {
            if (command == request)
                yield return (step, before);
        }

        var outcome = request.GetInterfaces()
            .FirstOrDefault(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(ICommand<>))
            ?.GetGenericArguments()[0];
        if (outcome is null || !typeof(Outcome).IsAssignableFrom(outcome))
            yield break;
        foreach (var (answered, answer) in _mappedAnswers)
        {
            if (answered == outcome)
                yield return (answer, false);
        }
    }

    // CommandEndpoint<TCommand…> and MappedCommandEndpoint<TRequest, TCommand…> of Koto.Api.FastEndpoints, found by name.
    private IEnumerable<(Type Command, MethodBase Step, bool Before)> EndpointSteps()
    {
        foreach (var type in Types.Where(type => type is { IsAbstract: false, IsClass: true }))
        {
            var chain = new List<Type>();
            Type? command = null;
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.IsGenericType && current.GetGenericTypeDefinition().FullName is { } name && name.StartsWith(Endpoints, StringComparison.Ordinal))
                {
                    var arguments = current.GetGenericArguments();
                    command = name[Endpoints.Length..].StartsWith("CommandEndpoint`", StringComparison.Ordinal) ? arguments[0]
                        : name[Endpoints.Length..].StartsWith("MappedCommandEndpoint`", StringComparison.Ordinal) && arguments.Length > 1 ? arguments[1]
                        : null;
                    break;
                }

                chain.Add(current);
            }

            if (command is null)
                continue;
            foreach (var step in chain.SelectMany(owner => owner.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                         .Where(method => method.Name is "CheckAsync" or "Answer" && !method.IsAbstract))
                yield return (command, step, step.Name == "CheckAsync");
        }
    }

    // `.ToHttpResultAsync(http, answer: Answer)`: the method (or lambda) loaded just before a mapper of an outcome.
    private IEnumerable<(Type Outcome, MethodBase Answer)> MappedAnswers()
    {
        foreach (var method in Types.SelectMany(MethodBodies.DeclaredBy))
        {
            MethodBase? loaded = null;
            foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
            {
                if (instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn)
                {
                    loaded = instruction.Member as MethodBase;
                    continue;
                }

                if (instruction.Member is MethodInfo { IsGenericMethod: true } mapper && loaded is not null
                    && Mappers.Contains(mapper.Name)
                    && mapper.DeclaringType?.FullName?.StartsWith(AspNetCore, StringComparison.Ordinal) == true
                    && mapper.GetGenericArguments() is [var outcome, _])
                {
                    yield return (outcome, MethodBodies.Definition(loaded));
                    loaded = null;
                }
            }
        }
    }

    /// <summary>
    /// The handlers of a domain event (ADR-040) as Koto runs them: those of the event's own type — a handler of a base
    /// type or an interface is never called for it — in the order of their full names, the order they are registered in.
    /// </summary>
    public IEnumerable<(Type Handler, MethodInfo Handle)> EventHandlersOf(Type @event) =>
        (from type in Types
         where type is { IsAbstract: false, IsInterface: false }
         from contract in type.GetInterfaces()
         where contract.IsGenericType && contract.GetGenericTypeDefinition().FullName == DomainEventHandler
               && contract.GetGenericArguments()[0] == @event
         select (type, type.GetInterfaceMap(contract).TargetMethods[0]))
        .OrderBy(handler => handler.type.FullName, StringComparer.Ordinal);

    // The handlers of each event, in the command's transaction, and the handlers of the events they raise in turn,
    // until an event comes round again. Their refusals join the command's trail: they are the command's answers.
    private void React(IEnumerable<Type> events, List<Type> chain, List<Reaction> reactions, Trail command)
    {
        foreach (var @event in events)
        {
            List<Type> path = [.. chain, @event];
            foreach (var (handler, handle) in EventHandlersOf(@event))
            {
                var trail = new Trail(handler.Name);
                Trace(handle, trail, [handle]);
                command.Groups.AddRange(trail.Groups);
                List<Type> raised = [.. trail.Events.Distinct()];
                var loops = raised.Where(path.Contains).ToList();
                reactions.Add(new Reaction(
                    @event, handler, chain.Count, [.. trail.Calls.Distinct()], raised, loops, [.. trail.Published.Distinct()],
                    [.. trail.Refreshed.Distinct()]));
                React(raised.Except(loops), path, reactions, command);
            }
        }
    }

    // A field binding requires: a parameter of the command's constructor that is neither nullable nor optional
    // (Koto's strict binding answers general.value.is-required when the request leaves it out).
    private static List<string> RequiredByBinding(Type request)
    {
        var constructor = request.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        if (constructor is null)
            return [];

        var nullability = new NullabilityInfoContext();
        return [.. constructor.GetParameters()
            .Where(parameter => !parameter.HasDefaultValue && !parameter.IsOptional && parameter.Name is not null)
            .Where(parameter => parameter.ParameterType.IsValueType
                ? Nullable.GetUnderlyingType(parameter.ParameterType) is null
                : nullability.Create(parameter).WriteState != NullabilityState.Nullable)
            .Select(parameter => parameter.Name!)];
    }

    // An answer is listed once. When the validator has bound an error to a field, the handler cannot answer it
    // again: the validator refused the request before the handler ran.
    private static List<Answer> Once(List<Answer> answers)
    {
        var listed = new List<Answer>();
        foreach (var answer in answers)
        {
            if (listed.Any(seen => seen.Error == answer.Error && seen.Rule == answer.Rule
                                   && (seen.Field == answer.Field || (answer.Error is not null && answer.Field is null && seen.Field is not null))))
                continue;
            listed.Add(answer);
        }

        return listed;
    }

    /// <summary>
    /// The records that enrich an error: a record deriving from <see cref="EnrichedError"/> whose constructor takes
    /// that error (<c>MeetupFullWithAlternative(MeetupFull Cause, …)</c>) is its fuller form.
    /// </summary>
    public static IEnumerable<(Type Fuller, Type Cause)> FullerForms(IEnumerable<Type> types) =>
        from type in types
        where !type.IsAbstract && type != typeof(EnrichedError) && typeof(EnrichedError).IsAssignableFrom(type)
        from parameter in type.GetConstructors().SelectMany(constructor => constructor.GetParameters())
        let cause = parameter.ParameterType
        where cause != typeof(Error) && cause != typeof(EnrichedError) && typeof(Error).IsAssignableFrom(cause)
        select (type, cause);

    // An operation refuses with X; the handler builds the fuller F(X …): the use case answers F, not X.
    private static List<Answer> Enrich(List<Answer> answers)
    {
        var built = answers.Where(answer => answer.Error is not null && typeof(EnrichedError).IsAssignableFrom(answer.Error)).ToList();
        var fullerOf = new Dictionary<Answer, Answer>();
        foreach (var answer in answers.Where(answer => answer.Error is not null && !built.Contains(answer)))
        {
            var fuller = built.FirstOrDefault(candidate =>
                FullerForms([candidate.Error!]).Any(form => form.Cause.IsAssignableFrom(answer.Error)));
            if (fuller is not null)
                fullerOf[answer] = fuller;
        }

        var used = fullerOf.Values.ToHashSet();
        return [.. answers
            .Where(answer => !used.Contains(answer))
            .Select(answer => fullerOf.TryGetValue(answer, out var fuller) ? answer with { Error = fuller.Error, Cause = answer.Error } : answer)];
    }

    /// <summary>The request a FluentValidation validator is written for, if <paramref name="type"/> is one.</summary>
    public static Type? ValidatedRequest(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition().FullName == FluentValidator)
                return current.GetGenericArguments()[0];
        }

        return null;
    }

    // ── Tracing ────────────────────────────────────────────────────────────────

    // Errors come in groups: one per operation called, one per error built in place. `x.Errors.ForField("X")` binds
    // the groups of the result it is called on — the operation whose result was stored in `x`; when the result
    // comes from elsewhere (Result.Traverse, a helper), the group just before it.
    private sealed class Trail(string origin)
    {
        public string Origin { get; } = origin;
        public List<Group> Groups { get; } = [];
        public List<MethodBase> Calls { get; } = [];
        public List<Type> Events { get; } = [];
        public List<Type> Published { get; } = [];
        public List<Type> Refreshed { get; } = [];
        public List<Type> Enriched { get; } = [];
        public void Add(string origin, IEnumerable<Type> errors, string? field = null, string? rule = null)
        {
            List<Type> list = [.. errors];
            if (list.Count > 0 || rule is not null)
                Groups.Add(new Group(origin, list, rule) { Field = field });
        }

        public void Bind(string field, List<Group>? groups)
        {
            if (groups is null)
            {
                if (Groups.Count > 0 && Groups[^1].Field is null)
                    Groups[^1].Field = field;
                return;
            }

            foreach (var group in groups.Where(group => group.Field is null))
                group.Field = field;
        }
    }

    private sealed record Group(string Origin, List<Type> Errors, string? Rule)
    {
        public string? Field { get; set; }
    }

    private void Trace(MethodBase method, Trail trail, HashSet<MethodBase> visited)
    {
        // nameof(command.Email) compiles to the string loaded just before the call.
        string? justLoaded = null;
        // `X.Create(…).Value` straight after the call: on a refusal it throws, it does not answer — drop the group.
        Group? justCalled = null;
        // The groups of the results kept in locals (in an async method: in fields of its state machine), and the
        // local read last — the one `.Errors.ForField(…)` is called on.
        var held = new Dictionary<object, List<Group>>();
        object? read = null;
        object? readJustNow = null;
        // How many groups there were when `read` was read: a group built after it (`new X(…).ForField(…)`) is the receiver.
        var groupsWhenRead = 0;
        foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
        {
            var loaded = justLoaded;
            justLoaded = instruction.OpCode == OpCodes.Ldstr ? instruction.Text : null;
            var called = justCalled;
            justCalled = null;
            var copied = readJustNow;
            readJustNow = instruction.Loads;
            if (instruction.Loads is { } slot)
            {
                read = slot;
                groupsWhenRead = trail.Groups.Count;
            }
            if (called is not null && instruction is { Invokes: true, Member: MethodInfo { Name: "get_Value" } value }
                && value.DeclaringType is { IsGenericType: true } result && result.GetGenericTypeDefinition() == typeof(Result<>))
            {
                trail.Groups.Remove(called);
                continue;
            }

            if (instruction.Stores is { } into)
            {
                if (called is not null) held[into] = [called];
                else if (copied is not null && held.TryGetValue(copied, out var groups)) held[into] = groups;
                else held.Remove(into);
            }

            if (!instruction.Invokes)
                continue;

            var target = (MethodBase)instruction.Member!;
            var owner = target.DeclaringType;

            if (target is ConstructorInfo && instruction.OpCode == OpCodes.Newobj && owner is not null)
            {
                if (IsError(owner))
                {
                    trail.Add(trail.Origin, [owner]);
                    continue;
                }

                if (typeof(IDomainEvent).IsAssignableFrom(owner)) trail.Events.Add(owner);
                if (typeof(IIntegrationEvent).IsAssignableFrom(owner)) trail.Published.Add(owner);
            }

            // readModels.Refresh<TProjection, TKey>(key): the projection is the first type argument.
            if (owner?.FullName == ReadModels && target is MethodInfo { Name: "Refresh", IsGenericMethod: true } refresh)
            {
                trail.Refreshed.Add(refresh.GetGenericArguments()[0]);
                continue;
            }

            if (owner?.FullName == ErrorEnrichment)
            {
                if (target.Name == "ForField" && loaded is not null)
                    trail.Bind(loaded, read is null || trail.Groups.Count > groupsWhenRead ? null : held.GetValueOrDefault(read));
                else if (target is MethodInfo { Name: "Enrich", IsGenericMethod: true } enrich) trail.Enriched.Add(enrich.GetGenericArguments()[0]);
                continue;
            }

            if (IsOperation(target) && !visited.Contains(MethodBodies.Definition(target)))
            {
                var facts = Of(target);
                trail.Calls.Add(MethodBodies.Definition(target));
                var groups = trail.Groups.Count;
                trail.Add(NameOf(target), facts.Refusals);
                justCalled = trail.Groups.Count > groups ? trail.Groups[^1] : null;
                trail.Events.AddRange(facts.Events);
                continue;
            }

            Follow(target, visited, definition => Trace(definition, trail, visited));
        }
    }

    // A validator's constructor: `RuleFor(c => c.Email)` names the field (an expression tree loads the getter with
    // ldtoken), `MustBeValueObject(Email.Create)` hands on the factory, Koto's rules add their own errors, and
    // FluentValidation's built-in rules are listed by name.
    private void TraceValidator(MethodBase method, Type request, Trail trail, HashSet<MethodBase> visited)
    {
        string? field = null;
        Type? fieldType = null;
        foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
        {
            if (instruction.OpCode == OpCodes.Ldtoken
                && instruction.Member is MethodInfo { IsSpecialName: true } getter
                && getter.Name.StartsWith("get_", StringComparison.Ordinal)
                && getter.DeclaringType!.IsAssignableFrom(request))
            {
                field = getter.Name[4..];
                fieldType = getter.ReturnType;
                continue;
            }

            if (!instruction.Invokes)
                continue;

            var target = (MethodBase)instruction.Member!;
            if (instruction.OpCode == OpCodes.Ldftn && IsOperation(target))
            {
                trail.Add(NameOf(target), Of(target).Refusals, field);
            }
            else if (target.DeclaringType?.Assembly.GetName().Name == KotoValidation)
            {
                var errors = new Trail("validator");
                var definition = MethodBodies.Definition(target);
                TraceWithin(definition, KotoValidation, errors, [definition]);
                // A number or a date is never absent: only a nullable one can answer "required".
                var absent = fieldType is null || !fieldType.IsValueType || Nullable.GetUnderlyingType(fieldType) is not null;
                trail.Add("validator", errors.Groups.SelectMany(group => group.Errors)
                    .Where(error => absent || error != typeof(Errors.General.ValueIsRequired)), field);
            }
            else if (target.DeclaringType?.FullName == FluentValidatorRules)
            {
                trail.Add("validator", [], field, rule: target.Name);
            }
            else
            {
                Follow(target, visited, definition => TraceValidator(definition, request, trail, visited));
            }
        }
    }

    // Errors a library method builds, following only that library (Koto.Validation's rules and their lambdas).
    private static void TraceWithin(MethodBase method, string assembly, Trail trail, HashSet<MethodBase> visited)
    {
        foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
        {
            if (!instruction.Invokes)
                continue;

            var target = (MethodBase)instruction.Member!;
            if (target is ConstructorInfo && instruction.OpCode == OpCodes.Newobj && IsError(target.DeclaringType))
                trail.Add("validator", [target.DeclaringType!]);
            else if (target.DeclaringType?.Assembly.GetName().Name == assembly && visited.Add(MethodBodies.Definition(target)))
                TraceWithin(MethodBodies.Definition(target), assembly, trail, visited);
        }
    }

    private void Follow(MethodBase target, HashSet<MethodBase> visited, Action<MethodBase> trace)
    {
        if (target.DeclaringType is not { } owner)
            return;
        var definition = MethodBodies.Definition(target);
        if (_own.Contains(owner.Assembly) && visited.Add(definition))
            trace(definition);
    }
}
