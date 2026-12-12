using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Koto.Infrastructure.EFCore.Consistency;

/// <summary>
/// Makes every save that changes an aggregate go through its root's concurrency token (ADR-029). EF Core checks a
/// token only on the rows it updates, so a new line in an order, or a changed owned value, would not look at the
/// order's token at all, and two parallel requests could both pass "at most N lines". Before the save:
/// <list type="bullet">
///   <item>a root whose part changed is updated too, so the database compares its token;</item>
///   <item>with a <c>Version</c> counter (providers without <c>xmin</c>) the root's version goes up by one.</item>
/// </list>
/// </summary>
internal static class AggregateVersions
{
    public static void Stamp(IReadOnlyList<EntityEntry> entries)
    {
        var roots = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var changedRoots = new List<EntityEntry>();

        foreach (var entry in entries)
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var root = FindRoot(entry, entries, depth: 0);
            if (root is null || root.State is EntityState.Added or EntityState.Deleted)
                continue;   // an insert has nothing to race with; a delete checks the token itself
            if (roots.Add(root.Entity))
                changedRoots.Add(root);
        }

        foreach (var root in changedRoots)
            Touch(root);
    }

    private static void Touch(EntityEntry root)
    {
        var token = root.Metadata.GetProperties().FirstOrDefault(p => p.IsConcurrencyToken);
        if (token is null)
            return;     // the aggregate opted out: the last writer wins

        if (token.Name == AggregateConcurrencyConvention.PropertyName && token.ClrType == typeof(long)
            && token.ValueGenerated == ValueGenerated.Never)
        {
            var version = root.Property(token.Name);
            version.CurrentValue = (long)version.OriginalValue! + 1;
            return;
        }

        if (root.State == EntityState.Modified)
            return;     // the update of the root compares the token already

        // A store-generated token (xmin, rowversion): an update of the root's row makes the database compare it.
        var column = root.Properties.FirstOrDefault(p =>
            !p.Metadata.IsPrimaryKey() && !p.Metadata.IsConcurrencyToken && p.Metadata.ValueGenerated == ValueGenerated.Never);
        if (column is null)
        {
            throw new InvalidOperationException(
                $"Koto: a part of aggregate {root.Metadata.DisplayName()} changed, but the root has no column to update, so its " +
                "concurrency token cannot be checked. Give the root a regular column, or a counter that Koto increments: " +
                ".Property<long>(\"Version\").IsConcurrencyToken(). To let the last writer win, .HasNoConcurrencyCheck().");
        }

        column.IsModified = true;
    }

    private static EntityEntry? FindRoot(EntityEntry entry, IReadOnlyList<EntityEntry> entries, int depth)
    {
        if (AggregateConcurrencyConvention.IsAggregateRoot(entry.Metadata.ClrType) && !entry.Metadata.IsOwned())
            return entry;
        if (depth > 16)
            return null;

        foreach (var foreignKey in entry.Metadata.GetForeignKeys())
        {
            // Only a principal that contains this entity: an owner, or a principal with a navigation down to it.
            if (!foreignKey.IsOwnership && foreignKey.PrincipalToDependent is null)
                continue;

            var values = foreignKey.Properties.Select(p => ValueOf(entry, p)).ToArray();
            if (values.Any(v => v is null))
                continue;

            var principalKey = foreignKey.PrincipalKey.Properties;
            var principal = entries.FirstOrDefault(e =>
                foreignKey.PrincipalEntityType.IsAssignableFrom(e.Metadata)
                && principalKey.Select((p, i) => Equals(e.Property(p.Name).CurrentValue, values[i])).All(equal => equal));
            if (principal is not null)
                return FindRoot(principal, entries, depth + 1);
        }

        return null;
    }

    private static object? ValueOf(EntityEntry entry, IProperty property)
    {
        var value = entry.State == EntityState.Deleted ? null : entry.Property(property.Name).CurrentValue;
        return value ?? entry.Property(property.Name).OriginalValue;
    }
}
