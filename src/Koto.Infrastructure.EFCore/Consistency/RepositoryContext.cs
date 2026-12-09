namespace Koto.Infrastructure.EFCore;

/// <summary>
/// The service's <see cref="KotoDbContext"/> as the generic <see cref="Repository{TAgg,TId}"/> receives it.
/// <c>AddKotoEFCore</c> registers <see cref="RepositoryContext{TContext}"/> for the scope's context. It exists so that
/// the container holds no second DbContext registration (Wolverine's <c>AutoApplyTransactions()</c> refuses to start
/// when it finds two), while Wolverine still sees that a handler taking a repository depends on the context.
/// </summary>
public abstract class RepositoryContext
{
    private protected RepositoryContext() { }

    /// <summary>The scope's context.</summary>
    public abstract KotoDbContext Context { get; }
}

/// <summary>The <see cref="RepositoryContext"/> of <typeparamref name="TContext"/>.</summary>
/// <typeparam name="TContext">The service's context.</typeparam>
/// <param name="context">The scope's context.</param>
public sealed class RepositoryContext<TContext>(TContext context) : RepositoryContext
    where TContext : KotoDbContext
{
    /// <inheritdoc/>
    public override KotoDbContext Context { get; } = context ?? throw new ArgumentNullException(nameof(context));
}
