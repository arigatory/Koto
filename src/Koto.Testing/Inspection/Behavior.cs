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

/// <summary>What a command or query does: the operations it calls, its possible answers, the events it causes.</summary>
internal sealed record UseCaseFacts(
    IReadOnlyList<string> Calls,
    IReadOnlyList<Answer> Answers,
    IReadOnlyList<Type> Events,
    IReadOnlyList<Type> Published,
    IReadOnlyList<Type> Enriched);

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

    private readonly HashSet<Assembly> _own;
    private readonly HashSet<Type> _modelTypes;
    private readonly Dictionary<MethodBase, OperationFacts?> _operations = [];

    public Behavior(IEnumerable<Assembly> assemblies)
    {
        _own = [.. assemblies];
        Types = [.. _own.SelectMany(AssemblyScanning.GetLoadableTypes)];
        _modelTypes = [.. Types.Where(type => IsAggregate(type) || IsValueObject(type))];
    }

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

    public static bool IsError(Type? type) =>
        type is { IsAbstract: false } && typeof(Error).IsAssignableFrom(type) && type != typeof(EnrichedError);

    public static IEnumerable<MethodInfo> Factories(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(Result<>).MakeGenericType(type))
            .OrderBy(method => method.MetadataToken);

    /// <summary>The public methods a type declares itself (no accessors, overrides or compiler-generated members).</summary>
    public static IEnumerable<MethodInfo> Operations(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName && !IsCompilerGenerated(method)
                             && method.GetBaseDefinition().DeclaringType == type)
            .OrderBy(method => method.MetadataToken);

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

    /// <summary>What <paramref name="request"/> may answer: its validators first, then its handler, in the order of the code.</summary>
    public UseCaseFacts UseCase(Type request)
    {
        var trail = new Trail("handler");

        foreach (var validator in Types.Where(type => !type.IsAbstract && ValidatedRequest(type) == request))
        {
            foreach (var constructor in validator.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                TraceValidator(constructor, request, trail, [constructor]);
        }

        foreach (var (_, handle) in HandlersOf(request))
            Trace(handle, trail, [handle]);

        var answers = new List<Answer>();
        foreach (var group in trail.Groups)
        {
            if (group.Rule is not null)
                answers.Add(new Answer(null, group.Rule, group.Field, group.Origin));
            foreach (var error in group.Errors)
                answers.Add(new Answer(error, null, group.Field, group.Origin));
        }

        return new UseCaseFacts(
            [.. trail.Calls.Distinct()],
            [.. Enrich([.. answers.DistinctBy(answer => (answer.Error, answer.Rule, answer.Field))])],
            [.. trail.Events.Distinct()],
            [.. trail.Published.Distinct()],
            [.. trail.Enriched.Distinct()]);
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

    // Errors come in groups: one per operation called, one per error built in place. `ForField("x")` binds the
    // group just before it — the idiom `if (x.IsFailure) return x.Errors.ForField(nameof(c.X));`.
    private sealed class Trail(string origin)
    {
        public string Origin { get; } = origin;
        public List<Group> Groups { get; } = [];
        public List<string> Calls { get; } = [];
        public List<Type> Events { get; } = [];
        public List<Type> Published { get; } = [];
        public List<Type> Enriched { get; } = [];
        public void Add(string origin, IEnumerable<Type> errors, string? field = null, string? rule = null)
        {
            List<Type> list = [.. errors];
            if (list.Count > 0 || rule is not null)
                Groups.Add(new Group(origin, list, rule) { Field = field });
        }

        public void BindLastGroup(string field)
        {
            if (Groups.Count > 0 && Groups[^1].Field is null)
                Groups[^1].Field = field;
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
        foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
        {
            var loaded = justLoaded;
            justLoaded = instruction.OpCode == OpCodes.Ldstr ? instruction.Text : null;
            var called = justCalled;
            justCalled = null;
            if (called is not null && instruction is { Invokes: true, Member: MethodInfo { Name: "get_Value" } value }
                && value.DeclaringType is { IsGenericType: true } result && result.GetGenericTypeDefinition() == typeof(Result<>))
            {
                trail.Groups.Remove(called);
                continue;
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

            if (owner?.FullName == ErrorEnrichment)
            {
                if (target.Name == "ForField" && loaded is not null) trail.BindLastGroup(loaded);
                else if (target is MethodInfo { Name: "Enrich", IsGenericMethod: true } enrich) trail.Enriched.Add(enrich.GetGenericArguments()[0]);
                continue;
            }

            if (IsOperation(target) && !visited.Contains(MethodBodies.Definition(target)))
            {
                var facts = Of(target);
                trail.Calls.Add(NameOf(target));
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
        foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
        {
            if (instruction.OpCode == OpCodes.Ldtoken
                && instruction.Member is MethodInfo { IsSpecialName: true } getter
                && getter.Name.StartsWith("get_", StringComparison.Ordinal)
                && getter.DeclaringType!.IsAssignableFrom(request))
            {
                field = getter.Name[4..];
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
                trail.Add("validator", errors.Groups.SelectMany(group => group.Errors), field);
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
