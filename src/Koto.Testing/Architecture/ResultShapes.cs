using System.Reflection;
using Koto.Application;

namespace Koto.Testing.Architecture;

/// <summary>
/// On HTTP a success is the result itself and only a refusal is the envelope <c>{ success, errors, … }</c> (ADR-041).
/// A client tells them apart by the status, but <c>ServiceHttpClient</c> and clients written the same way take any
/// object with a boolean <c>success</c> and an <c>errors</c> array for the envelope: a result shaped like that
/// (the summary of a batch import) would be read as a refusal. One test keeps the results of a service apart:
/// <code>
/// [Fact]
/// public void Results_do_not_look_like_the_envelope() =>
///     ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(PlaceOrderHandler).Assembly);
/// </code>
/// </summary>
public static class ResultShapes
{
    /// <summary>
    /// Asserts that no result of a command or query in <paramref name="application"/> (<c>ICommand&lt;T&gt;</c>,
    /// <c>IQuery&lt;T&gt;</c>) declares both a <c>Success</c> and an <c>Errors</c> property.
    /// </summary>
    /// <param name="application">The assembly with the commands and queries, e.g. <c>typeof(PlaceOrderHandler).Assembly</c>.</param>
    /// <exception cref="InvalidOperationException">Some results look like the envelope; the message names each with its request.</exception>
    public static void ShouldNotLookLikeTheEnvelope(Assembly application)
    {
        ArgumentNullException.ThrowIfNull(application);

        var alike = Requests(application)
            .SelectMany(request => ResultsOf(request).Select(result => (Request: request, Result: result)))
            .Where(pair => LooksLikeTheEnvelope(pair.Result))
            .Select(pair => $"  - {pair.Result.Name} (the result of {pair.Request.Name})")
            .Distinct()
            .ToArray();
        if (alike.Length == 0)
            return;

        throw new InvalidOperationException(
            "These results declare both Success and Errors, so a client reads them as the envelope of a refusal:\n" +
            string.Join('\n', alike) +
            "\nRename one of the two properties (Succeeded, Imported; Problems, Rejected).");
    }

    private static IEnumerable<Type> Requests(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = e.Types.Where(t => t is not null).ToArray()!;
        }

        return types.Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false });
    }

    private static IEnumerable<Type> ResultsOf(Type request) =>
        request.GetInterfaces()
            .Where(i => i.IsGenericType
                && (i.GetGenericTypeDefinition() == typeof(ICommand<>) || i.GetGenericTypeDefinition() == typeof(IQuery<>)))
            .Select(i => i.GetGenericArguments()[0]);

    private static bool LooksLikeTheEnvelope(Type result)
    {
        var names = result.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToArray();
        return names.Contains("Success", StringComparer.OrdinalIgnoreCase) && names.Contains("Errors", StringComparer.OrdinalIgnoreCase);
    }
}
