using System.Runtime.CompilerServices;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// The document types a store knew when it was built: those the service registered (<c>opts.Schema.For&lt;T&gt;()</c>,
/// projections) — the ones the schema check and <c>ApplyAllDatabaseChangesOnStartup()</c> see. Marten learns any other
/// type on first use, too late for both: outside Development its table does not exist and the first request fails with
/// 42P01 (review4-runtime 7). The commit refuses such a type in every environment, so a test finds it.
/// </summary>
internal static class RegisteredDocuments
{
    private static readonly ConditionalWeakTable<IDocumentStore, HashSet<Type>> Known = new();

    /// <summary>Takes the snapshot right after Marten builds the store, before any session can teach it more types.</summary>
    public static void RememberWhenBuilt(IServiceCollection services)
    {
        var index = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(IDocumentStore) && !services[i].IsKeyedService)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return;
        var marten = services[index];
        services[index] = ServiceDescriptor.Describe(typeof(IDocumentStore), provider => Remember(Build(marten, provider)), marten.Lifetime);
    }

    private static IDocumentStore Build(ServiceDescriptor marten, IServiceProvider provider) =>
        (IDocumentStore)(marten.ImplementationInstance
            ?? marten.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, marten.ImplementationType!));

    private static IDocumentStore Remember(IDocumentStore store)
    {
        Known.AddOrUpdate(store, [.. store.Options.AllKnownDocumentTypes().Select(mapping => mapping.DocumentType)]);
        return store;
    }

    /// <summary>Throws when the session is about to write a document type the store did not know when it was built.</summary>
    public static void Check(IDocumentSession session)
    {
        if (!Known.TryGetValue(session.DocumentStore, out var registered))
            return;

        var pending = session.PendingChanges;
        var unknown = pending.Inserts().Concat(pending.Updates()).Select(document => document.GetType())
            .Concat(pending.Deletions().Select(deletion => deletion.DocumentType))
            .Distinct()
            .Where(type => !registered.Any(known => known.IsAssignableFrom(type)))
            .Select(type => type.Name)
            .ToList();
        if (unknown.Count == 0)
            return;

        throw new InvalidOperationException(
            $"Koto: Marten does not know the document type(s) {string.Join(", ", unknown)}: they were not registered, so " +
            "neither the schema check at start nor ApplyAllDatabaseChangesOnStartup() covers them, and outside Development " +
            "their table does not exist. Register each one where Marten is configured: " +
            $"AddKotoMarten(connectionString, opts => {{ {string.Join(" ", unknown.Select(name => $"opts.Schema.For<{name}>();"))} }}).");
    }
}
