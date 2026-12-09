using System.Reflection;

namespace Koto.Application;

/// <summary>
/// A wiring rule that is checked once, before the first command runs: under the generic host when it starts,
/// otherwise at <see cref="KotoStartupExtensions.ValidateKoto"/> or the first dispatch. Koto packages register
/// their own checks (for example <c>Koto.Validation</c>: a validator that would never run); all problems are
/// reported together in one exception.
/// </summary>
public interface IKotoStartupCheck
{
    /// <summary>Returns one line per problem, each saying what is wrong and what to write instead; empty when all is well.</summary>
    IEnumerable<string> FindProblems(KotoStartupContext context);
}

/// <summary>What a <see cref="IKotoStartupCheck"/> can look at.</summary>
public sealed class KotoStartupContext
{
    internal KotoStartupContext(
        IServiceProvider services,
        IReadOnlyList<Assembly> assemblies,
        IReadOnlyList<Type> behaviors,
        IReadOnlyList<Type> requestTypes)
    {
        Services = services;
        Assemblies = assemblies;
        Behaviors = behaviors;
        RequestTypes = requestTypes;
    }

    /// <summary>The root service provider.</summary>
    public IServiceProvider Services { get; }

    /// <summary>The assemblies scanned by <c>AddKotoApplication</c>.</summary>
    public IReadOnlyList<Assembly> Assemblies { get; }

    /// <summary>The open-generic pipeline behaviors, in execution order (first = outermost).</summary>
    public IReadOnlyList<Type> Behaviors { get; }

    /// <summary>Every concrete command and query type in <see cref="Assemblies"/>.</summary>
    public IReadOnlyList<Type> RequestTypes { get; }
}
