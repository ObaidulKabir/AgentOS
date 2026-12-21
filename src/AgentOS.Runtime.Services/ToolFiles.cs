using System.Text.Json.Nodes;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Tools;

namespace AgentOS.Runtime.Services;

/// <summary>A tools or turns file that cannot be used. The message says what to fix.</summary>
public sealed class ToolFileException(string message) : Exception(message);

/// <summary>
/// Reads the two files a local run may be given (ADR-0039 amendment): the tools the agents may call, and the scripted
/// turns that answer the model in a recorded run. Both are plain JSON, so they can be written and reviewed by hand.
/// </summary>
public static class ToolFiles
{
    /// <summary>
    /// <c>{ "tools": { "Search": { "effect": "read.external", "method": "GET", "baseUrl": "https://...", "path": "/search",
    /// "description": "...", "parameters": { ... }, "idempotencyHeader": "Idempotency-Key", "apiKeyEnv": "SEARCH_KEY",
    /// "maxAnswerChars": 16000 } } }</c>.
    /// A key is read from the environment variable named, and never from the file.
    /// </summary>
    public static ToolCatalog ParseTools(string json, Func<string, string?> environment, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(environment);
        var tools = Members(json, "tools", "the tools file needs a \"tools\" object");
        var client = http ?? OpenAiCompatibleInferenceGateway.CreateHttpClient();

        var routes = new Dictionary<string, ToolRoute>(StringComparer.Ordinal);
        var httpBindings = new Dictionary<string, HttpToolBinding>(StringComparer.Ordinal);
        var mcpBindings = new Dictionary<string, McpToolBinding>(StringComparer.Ordinal);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, node) in tools)
        {
            if (node is not JsonObject entry)
            {
                throw new ToolFileException($"tool '{name}' must be an object");
            }

            var effect = Text(entry, "effect") ?? throw new ToolFileException($"tool '{name}' needs \"effect\"");
            try
            {
                if (entry["mcp"] is JsonObject server)
                {
                    // An MCP tool (ADR-0040): the server's endpoint and the tool's name on that server. Only Streamable HTTP is
                    // reached; a stdio server would start a local program, which waits for its own decision.
                    if (server["command"] is not null || server["args"] is not null
                        || (Text(server, "transport") is { } transport && transport is not ("http" or "streamable-http")))
                    {
                        throw new ToolFileException($"tool '{name}' names a stdio MCP server; only Streamable HTTP endpoints are supported (ADR-0040)");
                    }

                    var endpoint = Text(server, "endpoint") ?? throw new ToolFileException(
                        $"tool '{name}' needs \"mcp.endpoint\", the server's Streamable HTTP address; stdio servers are not supported (ADR-0040)");
                    var serverTool = Text(server, "tool") ?? name;
                    mcpBindings[name] = new McpToolBinding(name, effect, new Uri(endpoint), serverTool);
                }
                else
                {
                    // An HTTP tool (ADR-0039).
                    var path = Text(entry, "path") ?? throw new ToolFileException($"tool '{name}' needs \"path\"");
                    var baseUrl = Text(entry, "baseUrl") ?? throw new ToolFileException($"tool '{name}' needs \"baseUrl\"");
                    httpBindings[name] = new HttpToolBinding(
                        name, effect, Text(entry, "method") ?? "GET", new Uri(baseUrl), path, Text(entry, "idempotencyHeader"));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException)
            {
                throw new ToolFileException($"tool '{name}': {ex.Message}");
            }

            var parameters = entry["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object" };
            routes[name] = new ToolRoute(new ToolDefinition(name, Text(entry, "description") ?? name, parameters), effect, AnswerLimit(name, entry));

            if (Text(entry, "apiKeyEnv") is { } variable)
            {
                var key = environment(variable);
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new ToolFileException($"tool '{name}' needs the environment variable {variable}, which is not set");
                }

                keys[name] = key;
            }
        }

        if (routes.Count == 0)
        {
            throw new ToolFileException("the tools file names no tool");
        }

        // Each tool goes to the gateway for its kind; a run may mix HTTP and MCP tools.
        var owners = new Dictionary<string, IToolGateway>(StringComparer.Ordinal);
        var httpGateway = new HttpToolGateway(httpBindings, client, keys);
        var mcpGateway = new McpToolGateway(mcpBindings, client, keys);
        foreach (var name in httpBindings.Keys)
        {
            owners[name] = httpGateway;
        }

        foreach (var name in mcpBindings.Keys)
        {
            owners[name] = mcpGateway;
        }

        return new ToolCatalog(routes, new RoutedToolGateway(owners));
    }

    /// <summary>
    /// <c>{ "workItems": { "gather": [ { "content": "...", "toolCalls": [ { "id": "call-1", "name": "Search", "arguments": "{}" } ], "costUsd": 0.03 } ] } }</c>:
    /// the answers each work item gets, in order. A turn has text, tool calls, or both, and an optional non-negative
    /// <c>costUsd</c>. When <c>costUsd</c> is omitted the cost is unknown (<see langword="null"/>), never free, so the
    /// call keeps its budget reservation.
    /// </summary>
    public static IReadOnlyDictionary<string, IEnumerable<TurnResponse>> ParseTurns(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var items = Members(json, "workItems", "the turns file needs a \"workItems\" object");
        var scripts = new Dictionary<string, IEnumerable<TurnResponse>>(StringComparer.Ordinal);
        foreach (var (workItem, node) in items)
        {
            if (node is not JsonArray turns || turns.Count == 0)
            {
                throw new ToolFileException($"work item '{workItem}' needs a non-empty list of turns");
            }

            scripts[workItem] = turns.Select(turn => Turn(workItem, turn)).ToArray();
        }

        return scripts;
    }

    /// <summary>The highest limit a tool may set. Every later turn sends its answers to the model again, so a longer one costs each time.</summary>
    private const int HighestAnswerLimit = 100_000;

    private static int AnswerLimit(string name, JsonObject entry)
    {
        if (!entry.ContainsKey("maxAnswerChars"))
        {
            return StandardLoop.MaxToolAnswerChars;
        }

        return entry["maxAnswerChars"] is JsonValue value && value.TryGetValue<int>(out var limit) && limit is > 0 and <= HighestAnswerLimit
            ? limit
            : throw new ToolFileException($"tool '{name}' needs \"maxAnswerChars\" to be a whole number from 1 to {HighestAnswerLimit}");
    }

    private static TurnResponse Turn(string workItem, JsonNode? node)
    {
        if (node is not JsonObject entry)
        {
            throw new ToolFileException($"a turn of '{workItem}' must be an object");
        }

        var calls = new List<ToolCallRequest>();
        if (entry["toolCalls"] is JsonArray requested)
        {
            foreach (var call in requested)
            {
                if (call is not JsonObject request || Text(request, "id") is not { } id || Text(request, "name") is not { } name)
                {
                    throw new ToolFileException($"a tool call of '{workItem}' needs \"id\" and \"name\"");
                }

                calls.Add(new ToolCallRequest(id, name, Text(request, "arguments") ?? "{}"));
            }
        }

        var content = Text(entry, "content");
        if (content is null && calls.Count == 0)
        {
            throw new ToolFileException($"a turn of '{workItem}' needs \"content\", \"toolCalls\" or both");
        }

        decimal? costUsd = null;
        if (entry.ContainsKey("costUsd") && entry["costUsd"] is not null)
        {
            if (entry["costUsd"] is not JsonValue costValue || !costValue.TryGetValue<decimal>(out var parsedCost) || parsedCost < 0m)
            {
                throw new ToolFileException($"a turn of '{workItem}' needs \"costUsd\" to be a non-negative number");
            }

            costUsd = parsedCost;
        }

        // The offering is filled in when the turn is answered, so the file does not name one.
        return new TurnResponse(string.Empty, content, calls, costUsd);
    }

    private static IEnumerable<(string Name, JsonNode? Value)> Members(string json, string key, string missing)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new ToolFileException("the file must be a JSON object");
        var members = root[key] as JsonObject ?? throw new ToolFileException(missing);
        return members.Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    private static string? Text(JsonObject entry, string name) =>
        entry[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
