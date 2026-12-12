using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core.Reflection;
using Koto.Application;
using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine.Middleware;

/// <summary>
/// Marks the flow of every Wolverine handler of the service (<see cref="WolverineHandlerFlow"/>), so that storage can
/// refuse a save the handler makes itself (ADR-042). The mark is the first thing the handler's code does and the last
/// thing it undoes: the service's own middleware, the handler class's <c>Before</c> and <c>After</c> methods and the
/// handler run inside it, and it is undone when the handler throws as well.
/// </summary>
internal sealed class WolverineHandlerFlowPolicy : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        // Every chain Wolverine builds code for; it hands the ones it keeps per endpoint (a message with several
        // handlers, each on its own queue) to a policy as well. Wolverine's own handlers (its agents, its
        // acknowledgements) are written by hand and are not among them.
        foreach (var chain in chains)
            chain.Middleware.Insert(0, new WolverineHandlerFlowFrame(chain.MessageType));
    }
}

/// <summary>
/// <code>
/// var kotoWolverineHandlerRun = WolverineHandlerFlow.Enter(typeof(TMessage));
/// try { … the rest of the handler's code … } finally { WolverineHandlerFlow.Leave(kotoWolverineHandlerRun); }
/// </code>
/// Synchronous: the mark is written in the handler's own method, so what it awaits sees it, and what called it does not.
/// The run stays in a local of the generated method: the handler's own code cannot reach it to end it.
/// </summary>
internal sealed class WolverineHandlerFlowFrame(Type message) : SyncFrame
{
    private const string Run = "kotoWolverineHandlerRun";
    private static readonly string Flow = typeof(WolverineHandlerFlow).FullNameInCode();

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"var {Run} = {Flow}.{nameof(WolverineHandlerFlow.Enter)}(typeof({message.FullNameInCode()}));");
        writer.Write("BLOCK:try");
        Next?.GenerateCode(method, writer);
        writer.FinishBlock();
        writer.Write("BLOCK:finally");
        writer.Write($"{Flow}.{nameof(WolverineHandlerFlow.Leave)}({Run});");
        writer.FinishBlock();
    }
}
