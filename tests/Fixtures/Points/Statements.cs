using Koto.Application;
using Points.Domain;

namespace Points.Application.Statements;

// By its short name it comes first; by its full name — the order the handlers run in — last (review4-core Н4-2).
public sealed class AddToTheStatement : IDomainEventHandler<PointsSent>
{
    public Task<AppResult> HandleAsync(PointsSent sent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}
