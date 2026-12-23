using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Agents;

/// <summary>
/// The agent gateway's first implementation: A2A 1.0 over its JSON-RPC binding (ADR-0055, point 4). It reads an Agent Card,
/// takes the first JSON-RPC interface the card declares, and sends <c>SendMessage</c> there. Only the card's own host is called,
/// over https, or http on this machine.
/// </summary>
public sealed class A2AAgentGateway(HttpClient http) : IAgentGateway
{
    public const string ProtocolVersion = "1.0";
    public const string VersionHeader = "A2A-Version";
    private const string JsonRpcBinding = "JSONRPC";
    private const int MaxCardBytes = 256 * 1024;
    private const int MaxReplyBytes = 1024 * 1024;

    public async Task<AgentCard> ReadCardAsync(Uri cardUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cardUrl);
        if (!ExternalAgentsFile.IsAllowedAddress(cardUrl))
            throw new AgentGatewayException($"{cardUrl}: an Agent Card is read over https, or http on this machine only");

        using var response = await http.GetAsync(cardUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new AgentGatewayException($"{cardUrl}: the Agent Card was not returned ({(int)response.StatusCode})");

        var bytes = await ReadLimitedAsync(response.Content, MaxCardBytes, cardUrl, cancellationToken).ConfigureAwait(false);
        JsonNode? card;
        try
        {
            card = JsonNode.Parse(bytes);
        }
        catch (JsonException)
        {
            throw new AgentGatewayException($"{cardUrl}: the Agent Card is not JSON");
        }

        var endpoint = (card?["supportedInterfaces"] as JsonArray)?
            .OfType<JsonObject>()
            .FirstOrDefault(entry => string.Equals((string?)entry["protocolBinding"], JsonRpcBinding, StringComparison.OrdinalIgnoreCase))?["url"]
            ?.GetValue<string>();
        if (endpoint is null || !Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUrl))
            throw new AgentGatewayException($"{cardUrl}: the Agent Card declares no JSON-RPC interface");
        if (!ExternalAgentsFile.IsAllowedAddress(endpointUrl) || !SameHost(cardUrl, endpointUrl))
            throw new AgentGatewayException($"{cardUrl}: the card's endpoint {endpointUrl} is not on the card's own host over https");

        var skills = (card?["skills"] as JsonArray)?
            .OfType<JsonObject>()
            .Select(skill => (string?)skill["id"])
            .OfType<string>()
            .ToArray() ?? [];
        return new AgentCard(cardUrl, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)), endpointUrl, skills);
    }

    public async Task<AgentSendResult> SendMessageAsync(AgentCard card, AgentMessage message, string? bearerKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(message);
        var result = await CallAsync(card, RequestBody(message), "SendMessage", bearerKey, cancellationToken).ConfigureAwait(false);
        if (result?["task"] is JsonObject task)
            return TaskResult(task);
        if (result?["message"] is JsonObject direct)
        {
            var parts = ParseParts(direct["parts"] as JsonArray);
            var text = string.Join("\n", parts.Where(part => part.Kind == "text" && part.Text is not null).Select(part => part.Text));
            IReadOnlyList<AgentArtifact>? artifacts = parts.Count > 0 ? [new AgentArtifact(null, "reply", parts)] : null;
            return new AgentSendResult(null, null, text, artifacts);
        }

        throw new AgentGatewayException($"{card.Endpoint}: the answer to SendMessage holds neither a task nor a message");
    }

    public Task<AgentSendResult> GetTaskAsync(AgentCard card, string taskId, string? bearerKey, CancellationToken cancellationToken = default) =>
        TaskCallAsync(card, "GetTask", taskId, bearerKey, cancellationToken);

    public Task<AgentSendResult> CancelTaskAsync(AgentCard card, string taskId, string? bearerKey, CancellationToken cancellationToken = default) =>
        TaskCallAsync(card, "CancelTask", taskId, bearerKey, cancellationToken);

    /// <summary>The JSON-RPC request for a call on one task: <c>GetTask</c> or <c>CancelTask</c>, with the task's id.</summary>
    public static JsonObject TaskRequestBody(string method, string taskId) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = $"{method}:{taskId}",
        ["method"] = method,
        ["params"] = new JsonObject { ["id"] = taskId },
    };

    private async Task<AgentSendResult> TaskCallAsync(AgentCard card, string method, string taskId, string? bearerKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        var result = await CallAsync(card, TaskRequestBody(method, taskId), method, bearerKey, cancellationToken).ConfigureAwait(false);

        // The specification gives no example answer for these calls, so the task is read where it is: the result itself, or under "task".
        var task = result?["task"] as JsonObject ?? result as JsonObject;
        if (task?["status"] is null)
            throw new AgentGatewayException($"{card.Endpoint}: the answer to {method} holds no task");
        return TaskResult(task);
    }

    private static AgentSendResult TaskResult(JsonObject task)
    {
        var artifacts = ParseArtifacts(task["artifacts"] as JsonArray);
        return new AgentSendResult((string?)task["id"], (string?)task["status"]?["state"], null, artifacts);
    }

    private static IReadOnlyList<AgentArtifact>? ParseArtifacts(JsonArray? array)
    {
        if (array is null || array.Count == 0)
            return null;

        var list = new List<AgentArtifact>(array.Count);
        foreach (var entry in array.OfType<JsonObject>())
        {
            var parts = ParseParts(entry["parts"] as JsonArray);
            list.Add(new AgentArtifact((string?)entry["artifactId"], (string?)entry["name"], parts));
        }

        return list.Count == 0 ? null : list;
    }

    private static IReadOnlyList<AgentArtifactPart> ParseParts(JsonArray? array)
    {
        if (array is null || array.Count == 0)
            return [];

        var parts = new List<AgentArtifactPart>(array.Count);
        foreach (var part in array.OfType<JsonObject>())
        {
            var mediaType = (string?)part["mediaType"] ?? (string?)part["mimeType"];
            if (part["raw"] is not null)
                parts.Add(new AgentArtifactPart("raw", mediaType, null));
            else if (part["url"] is not null)
                parts.Add(new AgentArtifactPart("url", mediaType, null));
            else if (part["file"] is not null)
                parts.Add(new AgentArtifactPart("file", mediaType, null));
            else if (part["data"] is not null)
                parts.Add(new AgentArtifactPart("data", mediaType ?? "application/json", null));
            else if (part["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var text))
                parts.Add(new AgentArtifactPart("text", mediaType, text));
            else
                parts.Add(new AgentArtifactPart((string?)part["kind"] ?? "unknown", mediaType, null));
        }

        return parts;
    }

    /// <summary>
    /// Sends one JSON-RPC request and returns its result. A refusal, a JSON-RPC error or an unusable answer is definite; a lost
    /// connection or a timeout is not, because the request may have reached the agent.
    /// </summary>
    private async Task<JsonNode?> CallAsync(AgentCard card, JsonObject body, string method, string? bearerKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, card.Endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(VersionHeader, ProtocolVersion);
        if (!string.IsNullOrEmpty(bearerKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerKey);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new AgentGatewayException($"{card.Endpoint}: {method} could not reach the agent", definite: false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentGatewayException($"{card.Endpoint}: {method} got no answer in time", definite: false);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new AgentGatewayException($"{card.Endpoint}: {method} was refused ({(int)response.StatusCode})");

            var bytes = await ReadLimitedAsync(response.Content, MaxReplyBytes, card.Endpoint, cancellationToken).ConfigureAwait(false);
            JsonNode? reply;
            try
            {
                reply = JsonNode.Parse(bytes);
            }
            catch (JsonException)
            {
                throw new AgentGatewayException($"{card.Endpoint}: the answer to {method} is not JSON");
            }

            if (reply?["error"] is JsonObject error)
                throw new AgentGatewayException($"{card.Endpoint}: {method} failed: {(string?)error["message"] ?? "no message"} ({error["code"]?.ToJsonString() ?? "no code"})");
            return reply?["result"];
        }
    }

    /// <summary>
    /// The JSON-RPC request for one delegated work item (ADR-0055, point 5). Its only content is the goal, then each declared input
    /// by name: no working memory, conversation or key.
    /// </summary>
    public static JsonObject RequestBody(AgentMessage message)
    {
        var parts = new JsonArray { new JsonObject { ["text"] = message.Goal } };
        foreach (var input in message.Inputs)
            parts.Add(new JsonObject { ["text"] = $"{input.Name}: {input.Value}" });

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = message.MessageId,
            ["method"] = "SendMessage",
            ["params"] = new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["messageId"] = message.MessageId,
                    ["role"] = "ROLE_USER",
                    ["parts"] = parts,
                },
            },
        };
    }

    private static bool SameHost(Uri a, Uri b) =>
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, Uri from, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new AgentGatewayException($"{from}: the answer is larger than {limit} bytes");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
