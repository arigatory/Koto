using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Koto.Infrastructure.EFCore.Consistency;

/// <summary>
/// <c>GetByIdAsync</c> returns the aggregate whole (ADR-029): every entity an aggregate root contains (a
/// principal-to-dependent navigation, followed down) must load with the root, as an owned type (<c>OwnsOne</c> /
/// <c>OwnsMany</c>) or with <c>.Navigation(x => x.Items).AutoInclude()</c>. Otherwise the aggregate checks its rules
/// on an empty collection and nothing complains, so the model refuses to build. Navigations to another aggregate
/// root are references between aggregates and are not followed.
/// </summary>
internal sealed class WholeAggregateConvention : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
    {
        var problems = new List<string>();
        foreach (var root in modelBuilder.Metadata.GetEntityTypes())
        {
            if (AggregateConcurrencyConvention.IsAggregateRoot(root.ClrType) && !root.IsOwned())
                Collect(root, root, [root], problems);
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Koto: GetByIdAsync would load these aggregates without their parts, and their rules would run on missing data:\n - " +
                string.Join("\n - ", problems.Distinct()) +
                "\nLoad each part with the root: .Navigation(x => x.Items).AutoInclude() in OnModelCreating, or map it with " +
                "OwnsMany/OwnsOne. A navigation to another aggregate root is not a part; keep its id instead (ADR-029).");
        }
    }

    private static void Collect(
        IConventionEntityType root, IConventionEntityType owner, HashSet<IConventionEntityType> visited, List<string> problems)
    {
        foreach (var navigation in owner.GetNavigations().Cast<IConventionNavigationBase>().Concat(owner.GetSkipNavigations()))
        {
            if (navigation is IConventionNavigation { IsOnDependent: true })
                continue;   // points up, at the principal
            var target = navigation.TargetEntityType;
            if (AggregateConcurrencyConvention.IsAggregateRoot(target.ClrType) || !visited.Add(target))
                continue;

            if (!navigation.IsEagerLoaded)
                problems.Add($"{owner.DisplayName()}.{navigation.Name} ({target.DisplayName()}) in aggregate {root.DisplayName()}");

            Collect(root, target, visited, problems);
        }
    }
}
