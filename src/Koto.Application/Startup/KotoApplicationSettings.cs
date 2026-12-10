using System.Reflection;

namespace Koto.Application;

/// <summary>What every <c>AddKotoApplication</c> call configured, accumulated for the start-up checks.</summary>
internal sealed class KotoApplicationSettings
{
    private readonly List<Type> _behaviors = [];
    private readonly List<Assembly> _handlerCheckedAssemblies = [];

    public IReadOnlyList<Type> Behaviors => _behaviors;

    /// <summary>Assemblies whose handlers are expected to be complete (<c>ValidateHandlers</c> was on).</summary>
    public IReadOnlyList<Assembly> HandlerCheckedAssemblies => _handlerCheckedAssemblies;

    public bool CommandsRunWithoutTransactions { get; private set; }

    /// <summary>The registrations, read by the dependency check (the container does not list them).</summary>
    public Microsoft.Extensions.DependencyInjection.IServiceCollection? Services { get; set; }

    public void Add(KotoApplicationOptions options, IEnumerable<Assembly> assemblies)
    {
        foreach (var behavior in options.BehaviorTypes.Where(b => !_behaviors.Contains(b)))
            _behaviors.Add(behavior);
        CommandsRunWithoutTransactions |= options.CommandsRunWithoutTransactions;
        if (options.ValidateHandlers)
            _handlerCheckedAssemblies.AddRange(assemblies.Where(a => !_handlerCheckedAssemblies.Contains(a)));
    }
}
