using AwesomeAssertions;
using AwesomeAssertions.Execution;
using AwesomeAssertions.Primitives;
using Koto.Domain;

namespace Koto.Testing.Assertions;

/// <summary><c>Should()</c> for state-based aggregates: asserts on the domain events they raised.</summary>
public static class AggregateAssertionsExtensions
{
    /// <summary>
    /// Returns an assertions object for <paramref name="aggregate"/>:
    /// <c>order.Should().HaveRaised&lt;OrderCancelledDomainEvent&gt;()</c>. The usual object assertions
    /// (<c>NotBeNull</c>, <c>Be</c>, <c>BeSameAs</c>, …) stay available.
    /// </summary>
    public static AggregateAssertions<TAggregate> Should<TAggregate>(this TAggregate aggregate)
        where TAggregate : class, IHasDomainEvents =>
        new(aggregate, aggregate?.DomainEvents ?? [], AssertionChain.GetOrCreate());
}

/// <summary><c>Should()</c> for event-sourced aggregates: asserts on their uncommitted events.</summary>
public static class EventSourcedAggregateAssertionsExtensions
{
    /// <summary>
    /// Returns an assertions object for <paramref name="aggregate"/>:
    /// <c>account.Should().HaveRaised&lt;CoinsWithdrawn&gt;()</c>. The usual object assertions stay available.
    /// </summary>
    public static AggregateAssertions<TAggregate> Should<TAggregate>(this TAggregate aggregate)
        where TAggregate : class, IEventSourcedAggregate =>
        new(aggregate, aggregate?.UncommittedEvents ?? [], AssertionChain.GetOrCreate());
}

/// <summary>Assertions about the domain events an aggregate raised since they were last cleared.</summary>
/// <typeparam name="TAggregate">The aggregate type under test.</typeparam>
public sealed class AggregateAssertions<TAggregate> : ObjectAssertions<TAggregate, AggregateAssertions<TAggregate>>
    where TAggregate : class
{
    private readonly IReadOnlyList<IDomainEvent> _raised;

    /// <summary>Initializes the assertions for <paramref name="subject"/> and the events it raised.</summary>
    public AggregateAssertions(TAggregate subject, IReadOnlyList<IDomainEvent> raised, AssertionChain assertionChain)
        : base(subject, assertionChain) =>
        _raised = raised;

    /// <inheritdoc/>
    protected override string Identifier => "aggregate";

    private string RaisedNames => _raised.Count == 0
        ? "no events"
        : string.Join(", ", _raised.Select(e => e.GetType().Name));

    /// <summary>Asserts that at least one <typeparamref name="TEvent"/> was raised; <c>Which</c> is the first of them.</summary>
    public AndWhichConstraint<AggregateAssertions<TAggregate>, TEvent> HaveRaised<TEvent>(
        string because = "", params object[] becauseArgs)
        where TEvent : IDomainEvent
    {
        var matching = _raised.OfType<TEvent>().ToArray();
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(matching.Length > 0)
            .FailWith("Expected aggregate to have raised " + typeof(TEvent).Name + "{reason}, but it raised " + Escape(RaisedNames) + ".");
        return new AndWhichConstraint<AggregateAssertions<TAggregate>, TEvent>(this, matching.FirstOrDefault()!);
    }

    /// <summary>
    /// Asserts that a <typeparamref name="TEvent"/> satisfying <paramref name="condition"/> was raised;
    /// <c>Which</c> is the first of them. Use it to pick one event among several of the same type.
    /// </summary>
    public AndWhichConstraint<AggregateAssertions<TAggregate>, TEvent> HaveRaised<TEvent>(
        Func<TEvent, bool> condition, string because = "", params object[] becauseArgs)
        where TEvent : IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(condition);
        var matching = _raised.OfType<TEvent>().Where(condition).ToArray();
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(matching.Length > 0)
            .FailWith("Expected aggregate to have raised " + typeof(TEvent).Name + " matching the condition{reason}, but it raised " + Escape(RaisedNames) + ".");
        return new AndWhichConstraint<AggregateAssertions<TAggregate>, TEvent>(this, matching.FirstOrDefault()!);
    }

    /// <summary>Asserts that no <typeparamref name="TEvent"/> was raised.</summary>
    public AndConstraint<AggregateAssertions<TAggregate>> NotHaveRaised<TEvent>(
        string because = "", params object[] becauseArgs)
        where TEvent : IDomainEvent
    {
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(!_raised.OfType<TEvent>().Any())
            .FailWith("Expected aggregate not to have raised " + typeof(TEvent).Name + "{reason}, but it raised " + Escape(RaisedNames) + ".");
        return new AndConstraint<AggregateAssertions<TAggregate>>(this);
    }

    /// <summary>Asserts that the aggregate raised no events at all — what a rejected operation should leave behind.</summary>
    public AndConstraint<AggregateAssertions<TAggregate>> HaveRaisedNothing(
        string because = "", params object[] becauseArgs)
    {
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(_raised.Count == 0)
            .FailWith("Expected aggregate to have raised nothing{reason}, but it raised " + Escape(RaisedNames) + ".");
        return new AndConstraint<AggregateAssertions<TAggregate>>(this);
    }

    // FailWith treats braces as placeholders; text rendered into the message must not be read as one.
    private static string Escape(string text) =>
        text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
}
