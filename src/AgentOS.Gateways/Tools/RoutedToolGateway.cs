using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Tools;

/// <summary>
/// Sends each call to the gateway that owns its capability, so HTTP and MCP tools can be used in one run. A capability
/// with no route is refused before anything is sent.
/// </summary>
public sealed class RoutedToolGateway(IReadOnlyDictionary<string, IToolGateway> routes) : IToolGateway
{
    private readonly Dictionary<string, IToolGateway> _routes = new(routes ?? throw new ArgumentNullException(nameof(routes)), StringComparer.Ordinal);

    public Task<ToolCallOutcome> InvokeAsync(
        string capability, string idempotencyKey, IReadOnlyDictionary<string, JsonNode?> arguments, CancellationToken cancellationToken = default)
    {
        if (!_routes.TryGetValue(capability, out var gateway))
        {
            throw new ToolRefusedException($"no tool is bound to capability '{capability}'");
        }

        return gateway.InvokeAsync(capability, idempotencyKey, arguments, cancellationToken);
    }
}
