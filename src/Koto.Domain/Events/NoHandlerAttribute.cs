namespace Koto.Domain;

/// <summary>
/// Marks a domain event nothing in the service reacts to (ADR-040). Every other domain event needs a handler
/// (<c>IDomainEventHandler&lt;TEvent&gt;</c>), or the service does not start: an event an author meant to handle and
/// forgot would be a rule that never runs. A marked event that does have a handler also stops the start: remove the mark.
/// <code>
/// [NoHandler] // recorded on the aggregate; no reaction in this service yet
/// public sealed record AccountFrozen(AccountId AccountId) : DomainEvent;
/// </code>
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class NoHandlerAttribute : Attribute;
