namespace Koto.Infrastructure.EFCore;

/// <summary>
/// The service's <see cref="KotoDbContext"/> as the generic <see cref="Repository{TAgg,TId}"/> receives it.
/// <c>AddKotoEFCore</c> registers <see cref="RepositoryContext{TContext}"/> for the scope's context, so the generic
/// repository (open over the aggregate, not the context) finds it.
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
