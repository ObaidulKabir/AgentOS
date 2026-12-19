using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Tools;

namespace AgentOS.Agent;

/// <summary>
/// A tool a model may ask for, with the effect class its capability declares (ADR-0039). An answer longer than
/// <see cref="MaxAnswerChars"/> is cut before it is journaled and shown to the model.
/// </summary>
public sealed record ToolRoute(ToolDefinition Definition, string EffectClass, int MaxAnswerChars = StandardLoop.MaxToolAnswerChars);

/// <summary>
/// The tools this runtime can call, by capability name, and the gateway that calls them. A step offers the model only
/// the names it lists (<see cref="WorkStep.Tools"/>); a tool outside that list is never offered.
/// </summary>
public sealed class ToolCatalog(IReadOnlyDictionary<string, ToolRoute> routes, IToolGateway gateway)
{
    public IReadOnlyDictionary<string, ToolRoute> Routes { get; } =
        new Dictionary<string, ToolRoute>(routes ?? throw new ArgumentNullException(nameof(routes)), StringComparer.Ordinal);

    public IToolGateway Gateway { get; } = gateway ?? throw new ArgumentNullException(nameof(gateway));
}
