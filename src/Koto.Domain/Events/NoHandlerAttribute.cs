namespace Koto.Domain;

/// <summary>
/// Marks a domain event nothing in the service reacts to (ADR-040). Every other domain event needs a handler
/// (<c>IDomainEventHandler&lt;TEvent&gt;</c>), or the service does not start: an event an author meant to handle and
/// forgot would be a rule that never runs. A marked event that does have a handler also stops the start: remove the mark.
/// <code>
/// [NoHandler] // recorded on the aggregate; no reaction in this service yet
/// public sealed record AccountFrozen(AccountId AccountId) : DomainEvent;
/// </code>
/// The mark is inherited: an aggregate whose events record its state (event sourcing) has one base type of events
/// marked once; an event of it that gains a handler derives from <c>DomainEvent</c> directly.
/// <code>
/// [NoHandler] public abstract record LedgerEvent : DomainEvent;
/// public sealed record LedgerOpened(LedgerId Ledger) : LedgerEvent;
/// </code>
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class NoHandlerAttribute : Attribute;
