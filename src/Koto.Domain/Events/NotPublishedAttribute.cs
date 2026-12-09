namespace Koto.Domain;

/// <summary>
/// Marks a domain event nobody in the service reacts to: the unit of work does not publish it, and the startup check of
/// Koto messaging does not demand a handler for it (ADR-030). Every other domain event raised by an aggregate must have
/// a handler (or a <c>DomainEventTranslator</c>), or the service does not start — an event that has nowhere to go is
/// otherwise dropped without a word. A marked event that does have a handler also stops the start: remove the mark.
/// <code>
/// [NotPublished] // recorded on the aggregate; no reaction in this service yet
/// public sealed record AccountFrozen(AccountId AccountId) : DomainEvent;
/// </code>
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class NotPublishedAttribute : Attribute;
