using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Koto.Infrastructure.EFCore;

/// <summary>Koto settings of an aggregate's EF Core mapping.</summary>
public static class EntityTypeBuilderExtensions
{
    internal const string NoConcurrencyCheckAnnotation = "Koto:NoConcurrencyCheck";

    /// <summary>
    /// Turns off the optimistic concurrency check that <see cref="KotoDbContext"/> gives every aggregate: the last
    /// writer wins. Use it only for an aggregate whose invariants cannot be broken by two writers at once
    /// (an append-only log, a cache entry); the default protects the rest.
    /// </summary>
    public static EntityTypeBuilder<TEntity> HasNoConcurrencyCheck<TEntity>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(NoConcurrencyCheckAnnotation, true);
        return builder;
    }
}
