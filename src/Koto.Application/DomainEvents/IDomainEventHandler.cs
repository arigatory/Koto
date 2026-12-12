using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// A rule "when <typeparamref name="TEvent"/> happens, do this", run in the transaction of the command that raised the
/// event, before it commits (ADR-040). It may change another aggregate through its repository and publish integration
/// events; a failed result or an exception refuses the whole command, and nothing of it is saved or sent.
/// <code>
/// public sealed class CreditTheRecipient(IAccountRepository accounts) : IDomainEventHandler&lt;PointsSent&gt;
/// {
///     public async Task&lt;AppResult&gt; HandleAsync(PointsSent sent, CancellationToken ct)
///     {
///         var recipient = await accounts.GetByIdAsync(sent.To, ct);
///         if (recipient is null) return new AccountNotFound(sent.To);
///         return recipient.Receive(sent.Points);
///     }
/// }
/// </code>
/// A handler does not call other systems (the rollback cannot take a call back, and a repeated command calls again)
/// and does not send commands: what must happen after the commit is an integration event, even when the same service
/// listens to it. <c>AddKotoApplication</c> finds handlers in the scanned assemblies; several handlers of one event run
/// in the order of their full type names. Handlers are found by the exact type of the event: a handler of a base event
/// type or an interface would never run, so the service does not start with one.
/// </summary>
/// <typeparam name="TEvent">The domain event this handler reacts to.</typeparam>
public interface IDomainEventHandler<TEvent>
    where TEvent : IDomainEvent
{
    /// <summary>Reacts to <paramref name="domainEvent"/>: <c>AppResult.Ok</c>, or the errors that refuse the command.</summary>
    Task<AppResult> HandleAsync(TEvent domainEvent, CancellationToken ct);
}
