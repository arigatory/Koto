using Koto.Application;
using Points.Domain;

namespace Points.Application.Statements;

// By its short name it comes first; by its full name — the order the handlers run in — last (review4-core Н4-2).
// It asks for the statement of the sender, a read model, to be refreshed when the command commits (ADR-045).
public sealed class AddToTheStatement(IReadModels readModels) : IDomainEventHandler<PointsSent>
{
    public Task<AppResult> HandleAsync(PointsSent sent, CancellationToken ct)
    {
        readModels.Refresh<StatementProjection, AccountId>(sent.From);
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>The statement of an account, kept ready for reading.</summary>
public sealed class StatementProjection : IReadModelProjection<AccountId>
{
    public Task<AppResult> RefreshAsync(IReadOnlyCollection<AccountId> accounts, CancellationToken ct) =>
        Task.FromResult(AppResult.Ok);
}
