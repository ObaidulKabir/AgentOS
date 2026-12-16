using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Tools;

/// <summary>
/// Calls the tool behind a capability (ADR-0039). The loop depends on this interface, so a new kind of tool (for
/// example MCP) is a new implementation, not a change to the loop.
/// </summary>
public interface IToolGateway
{
    Task<ToolCallOutcome> InvokeAsync(
        string capability, string idempotencyKey, IReadOnlyDictionary<string, JsonNode?> arguments, CancellationToken cancellationToken = default);
}
