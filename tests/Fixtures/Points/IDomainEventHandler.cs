// The contract ADR-040 adds to Koto.Application, declared here until it is there: the map finds it by its name.
// Delete this file once Koto.Application has the interface.
using Koto.Domain;

namespace Koto.Application;

public interface IDomainEventHandler<in TEvent>
    where TEvent : IDomainEvent
{
    Task<AppResult> HandleAsync(TEvent domainEvent, CancellationToken ct);
}
