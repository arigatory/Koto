using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Koto.Infrastructure.EFCore.Consistency;

/// <summary>
/// Gives every aggregate root an optimistic concurrency token (ADR-029), unless it already has one or opted out
/// with <see cref="EntityTypeBuilderExtensions.HasNoConcurrencyCheck{TEntity}"/>:
/// <list type="bullet">
///   <item>PostgreSQL (Npgsql): the <c>xmin</c> system column, mapped as a <see cref="uint"/> shadow property:
///   no column to add, PostgreSQL changes it on every update;</item>
///   <item>other providers: a <see cref="long"/> shadow property <c>Version</c> that <see cref="KotoDbContext"/>
///   increments on every save that changes the aggregate.</item>
/// </list>
/// </summary>
internal sealed class AggregateConcurrencyConvention(bool postgres) : IModelFinalizingConvention
{
    public const string PropertyName = "Version";

    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes().ToList())
        {
            if (!IsAggregateRoot(entityType.ClrType) || entityType.IsOwned() || entityType.BaseType is not null)
                continue;
            if (entityType.FindAnnotation(EntityTypeBuilderExtensions.NoConcurrencyCheckAnnotation)?.Value is true)
                continue;
            if (entityType.GetProperties().Any(p => p.IsConcurrencyToken))
                continue;   // the service configured its own token

            if (entityType.FindProperty(PropertyName) is { } taken)
            {
                throw new InvalidOperationException(
                    $"Koto: aggregate {entityType.DisplayName()} has a property '{PropertyName}', the name Koto gives the " +
                    "optimistic concurrency token. Make it the token (.Property(x => x.Version).IsConcurrencyToken()), " +
                    $"rename it, or turn the check off with .HasNoConcurrencyCheck() (ADR-029). Property: {taken.ClrType.Name}.");
            }

            var token = postgres
                ? entityType.Builder.Property(typeof(uint), PropertyName)!
                : entityType.Builder.Property(typeof(long), PropertyName)!;
            token.IsConcurrencyToken(true);
            if (postgres)
            {
                token.ValueGenerated(ValueGenerated.OnAddOrUpdate);
                token.HasColumnName("xmin");
                token.HasColumnType("xid");
            }
            else
            {
                token.ValueGenerated(ValueGenerated.Never);
            }

            // Owned types in the aggregate's table share the row and read the same xmin. With a counter they need no
            // copy: KotoDbContext bumps the root's Version whenever an owned value changes, in the same UPDATE.
            if (!postgres)
                continue;
            foreach (var shared in SharedTableOwnedTypes(entityType))
            {
                var copy = shared.Builder.Property(typeof(uint), PropertyName)!;
                copy.IsConcurrencyToken(true);
                copy.ValueGenerated(ValueGenerated.OnAddOrUpdate);
                copy.HasColumnName("xmin");
                copy.HasColumnType("xid");
            }
        }
    }

    private static IEnumerable<IConventionEntityType> SharedTableOwnedTypes(IConventionEntityType owner)
    {
        var table = owner.GetTableName();
        foreach (var navigation in owner.GetNavigations())
        {
            var target = navigation.TargetEntityType;
            if (!target.IsOwned() || navigation.IsCollection || target.GetTableName() != table)
                continue;
            yield return target;
            foreach (var nested in SharedTableOwnedTypes(target))
                yield return nested;
        }
    }

    internal static bool IsAggregateRoot(Type? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(AggregateRoot<>))
                return true;
        }

        return false;
    }
}
