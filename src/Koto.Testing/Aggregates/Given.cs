using System.Reflection;
using System.Runtime.ExceptionServices;
using Koto.Domain;

namespace Koto.Testing.Aggregates;

/// <summary>
/// Starting points for aggregate tests. An event-sourced aggregate is tested the way it lives — given its
/// history, do something, look at the outcome and at what it raised:
/// <code>
/// var account = Given.History&lt;Account&gt;(new AccountOpened(id), new CoinsDeposited(10));
///
/// account.Withdraw(15).Should().BeFailureWith&lt;InsufficientFunds&gt;();
/// account.Should().HaveRaisedNothing();
/// </code>
/// A state-based aggregate needs no helper: build it with its own factory and methods.
/// </summary>
public static class Given
{
    /// <summary>
    /// Rebuilds an event-sourced aggregate from <paramref name="events"/> (oldest first), exactly as a
    /// repository would. The aggregate starts with no uncommitted events, so everything it raises
    /// afterwards belongs to the behaviour under test.
    /// </summary>
    /// <typeparam name="TAggregate">An aggregate deriving from <see cref="EventSourcedAggregateRoot{TId}"/>.</typeparam>
    /// <exception cref="InvalidOperationException"><typeparamref name="TAggregate"/> does not derive from <see cref="EventSourcedAggregateRoot{TId}"/>.</exception>
    public static TAggregate History<TAggregate>(params IDomainEvent[] events)
        where TAggregate : class, IEventSourcedAggregate
    {
        ArgumentNullException.ThrowIfNull(events);

        var root = EventSourcedRootOf(typeof(TAggregate)) ?? throw new InvalidOperationException(
            $"{typeof(TAggregate).Name} does not derive from EventSourcedAggregateRoot<TId>, so Koto cannot replay events into it. " +
            "Rebuild it with its own factory instead.");

        var reconstitute = root
            .GetMethod(nameof(EventSourcedAggregateRoot<int>.Reconstitute), BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(TAggregate));

        try
        {
            return (TAggregate)reconstitute.Invoke(null, [events])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // Surface what the aggregate's own Apply threw, with its original stack trace.
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static Type? EventSourcedRootOf(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(EventSourcedAggregateRoot<>))
                return current;
        }

        return null;
    }
}
