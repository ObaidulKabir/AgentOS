using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Inference;

/// <summary>A tool the model may ask for: its name, what it does, and the JSON Schema of its arguments.</summary>
public sealed record ToolDefinition(string Name, string Description, JsonNode Parameters);

/// <summary>A tool request from the model. <see cref="ArgumentsJson"/> is the model's own text, which the Tool Gateway checks.</summary>
public sealed record ToolCallRequest(string Id, string Name, string ArgumentsJson);

/// <summary>
/// One message in a turn. An assistant message may carry <see cref="ToolCalls"/>; a tool message carries the
/// <see cref="ToolCallId"/> of the request it answers and the answer as <see cref="Content"/>.
/// </summary>
public sealed record TurnMessage(string Role, string? Content = null, IReadOnlyList<ToolCallRequest>? ToolCalls = null, string? ToolCallId = null);

/// <summary><see cref="WorkItemName"/> lets a recorded gateway pick the script of the work item; a live provider ignores it.</summary>
public sealed record TurnRequest(string OfferingId, IReadOnlyList<TurnMessage> Messages, IReadOnlyList<ToolDefinition> Tools, string WorkItemName = "");

/// <summary>What the model answered: text, tool requests, or both. <see cref="CostUsd"/> is null when the provider reported none.</summary>
public sealed record TurnResponse(string OfferingId, string? Content, IReadOnlyList<ToolCallRequest> ToolCalls, decimal? CostUsd = null, int? InputTokens = null, int? OutputTokens = null);
