using System.Reflection;
using Koto.Domain;
using Koto.Messaging.Wolverine.Inspection;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Which domain events a type creates, read from its compiled code (<c>newobj</c> of an <see cref="IDomainEvent"/>
/// constructor), lambdas, local functions and async state machines included. Used once at startup by
/// <see cref="DomainEventRoutesCheck"/> to tell the events of event-sourced aggregates — they stay in their stream —
/// from the events an EF Core aggregate publishes.
/// </summary>
internal static class RaisedEvents
{
    /// <summary>The domain event types whose constructors <paramref name="type"/> (and its nested types) call.</summary>
    public static IEnumerable<Type> By(Type type) =>
        CompiledCode.MethodsOf(type)
            .SelectMany(CompiledCode.CallsIn)
            .OfType<ConstructorInfo>()
            .Select(c => c.DeclaringType)
            .OfType<Type>()
            .Where(t => typeof(IDomainEvent).IsAssignableFrom(t))
            .Distinct();
}
