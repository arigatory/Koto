namespace Koto.Application;

/// <summary>
/// Dispatches commands and queries to their handlers, running them through the
/// registered <see cref="IPipelineBehavior{TRequest,TResponse}"/> chain.
/// </summary>
public interface ICqrsDispatcher
{
    /// <summary>Sends a void command through the pipeline.</summary>
    /// <exception cref="NestedCommandException">Sent from inside a command or a domain event handler: a command never sends a command.</exception>
    Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default);

    /// <summary>Sends a result-bearing command through the pipeline.</summary>
    /// <exception cref="NestedCommandException">Sent from inside a command or a domain event handler: a command never sends a command.</exception>
    Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default);

    /// <summary>Dispatches a query through the pipeline.</summary>
    Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default);
}
