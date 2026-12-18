using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Inference;

/// <summary>
/// Calls Anthropic's native Messages API for each offering it has a connection for (ADR-0049).
/// The instruction is the top-level <c>system</c> field; the input is one user message. Tool turns
/// map Agent OS roles onto Anthropic's content blocks (<c>tool_use</c> / <c>tool_result</c>).
/// Every failure other than the caller's own cancellation becomes an <see cref="InferenceException"/>,
/// so a run that cannot reach the model stays resumable. Safe for concurrent calls.
/// </summary>
public sealed class AnthropicMessagesInferenceGateway : IInferenceGateway
{
    private const int MaxErrorDetail = 300;
    private const int DefaultMaxTokens = 8192;
    private const string AnthropicVersion = "2023-06-01";

    private readonly Dictionary<string, ProviderConnection> _connections;
    private readonly HttpClient _http;

    public AnthropicMessagesInferenceGateway(IReadOnlyDictionary<string, ProviderConnection> connections, HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(http);
        foreach (var (id, connection) in connections)
        {
            if (connection.Adapter != InferenceAdapterKind.AnthropicMessages)
            {
                throw new ArgumentException(
                    $"Offering '{id}' is not an Anthropic Messages connection (adapter {connection.Adapter}).",
                    nameof(connections));
            }
        }

        _connections = new Dictionary<string, ProviderConnection>(connections, StringComparer.Ordinal);
        _http = http;
    }

    public async Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = Connection(request.OfferingId);
        var payload = new JsonObject
        {
            ["model"] = connection.ModelId,
            ["max_tokens"] = DefaultMaxTokens,
            ["system"] = request.Instruction,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = request.InputText }),
        };

        var body = await PostAsync(request.OfferingId, connection, payload, cancellationToken).ConfigureAwait(false);
        var (content, calls) = AnswerOf(request.OfferingId, body, connection);
        if (calls.Count > 0)
        {
            throw new InferenceException($"Offering '{request.OfferingId}' asked for a tool on a plain completion{Detail(body, connection)}.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InferenceException($"Offering '{request.OfferingId}' returned no text{Detail(body, connection)}.");
        }

        return new InferenceResponse(request.OfferingId, content, CostOf(body, connection.Price));
    }

    public async Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = Connection(request.OfferingId);
        var (system, messages) = ToAnthropicMessages(request.Messages);
        var payload = new JsonObject
        {
            ["model"] = connection.ModelId,
            ["max_tokens"] = DefaultMaxTokens,
            ["messages"] = messages,
        };
        if (!string.IsNullOrWhiteSpace(system))
        {
            payload["system"] = system;
        }

        if (request.Tools.Count > 0)
        {
            payload["tools"] = new JsonArray(request.Tools.Select(tool => (JsonNode?)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = tool.Parameters.DeepClone(),
            }).ToArray());
        }

        var body = await PostAsync(request.OfferingId, connection, payload, cancellationToken).ConfigureAwait(false);
        var (content, calls) = AnswerOf(request.OfferingId, body, connection);
        if (content is null && calls.Count == 0)
        {
            throw new InferenceException($"Offering '{request.OfferingId}' returned neither text nor a tool request{Detail(body, connection)}.");
        }

        return new TurnResponse(request.OfferingId, content, calls, CostOf(body, connection.Price));
    }

    private ProviderConnection Connection(string offeringId) =>
        _connections.TryGetValue(offeringId, out var connection)
            ? connection
            : throw new InferenceException($"No provider connection for offering '{offeringId}'.");

    private async Task<string> PostAsync(string offeringId, ProviderConnection connection, JsonObject payload, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(connection))
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.TryAddWithoutValidation("x-api-key", connection.ApiKey);
        message.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                throw new InferenceException(
                    $"Offering '{offeringId}' failed: the provider answered {code}{Detail(body, connection)}.",
                    isTransportFailure: code >= 500);
            }

            return body;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new InferenceException($"Offering '{offeringId}' timed out.", isTransportFailure: true);
        }
        catch (HttpRequestException ex)
        {
            throw new InferenceException(
                $"Offering '{offeringId}' could not be reached: {Redact(ex.Message, connection)}",
                isTransportFailure: true);
        }
    }

    private static Uri Endpoint(ProviderConnection connection) =>
        new(connection.ApiBaseUrl.AbsoluteUri.TrimEnd('/') + "/messages");

    private static (string? System, JsonArray Messages) ToAnthropicMessages(IReadOnlyList<TurnMessage> messages)
    {
        string? system = null;
        var result = new JsonArray();
        JsonArray? pendingToolResults = null;

        void FlushToolResults()
        {
            if (pendingToolResults is null)
            {
                return;
            }

            result.Add(new JsonObject { ["role"] = "user", ["content"] = pendingToolResults });
            pendingToolResults = null;
        }

        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case "system":
                    FlushToolResults();
                    if (!string.IsNullOrWhiteSpace(message.Content))
                    {
                        system = system is null ? message.Content : system + "\n" + message.Content;
                    }

                    break;

                case "user":
                    FlushToolResults();
                    result.Add(new JsonObject { ["role"] = "user", ["content"] = message.Content ?? "" });
                    break;

                case "assistant":
                    FlushToolResults();
                    result.Add(new JsonObject { ["role"] = "assistant", ["content"] = AssistantContent(message) });
                    break;

                case "tool":
                    pendingToolResults ??= [];
                    pendingToolResults.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = message.ToolCallId ?? "",
                        ["content"] = message.Content ?? "",
                    });
                    break;

                default:
                    FlushToolResults();
                    result.Add(new JsonObject { ["role"] = "user", ["content"] = message.Content ?? "" });
                    break;
            }
        }

        FlushToolResults();
        return (system, result);
    }

    private static JsonNode AssistantContent(TurnMessage message)
    {
        if (message.ToolCalls is not { Count: > 0 })
        {
            return JsonValue.Create(message.Content ?? "")!;
        }

        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            content.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
        }

        foreach (var call in message.ToolCalls)
        {
            content.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = call.Id,
                ["name"] = call.Name,
                ["input"] = ParseArguments(call.ArgumentsJson),
            });
        }

        return content;
    }

    private static JsonNode ParseArguments(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(argumentsJson) ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private (string? Content, IReadOnlyList<ToolCallRequest> Calls) AnswerOf(string offeringId, string body, ProviderConnection connection)
    {
        using var document = ParseAnswer(offeringId, body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("content", out var blocks)
            || blocks.ValueKind != JsonValueKind.Array)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a Messages response.");
        }

        string? text = null;
        var calls = new List<ToolCallRequest>();
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            switch (type.GetString())
            {
                case "text":
                    if (block.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(textValue.GetString()))
                    {
                        text = text is null ? textValue.GetString() : text + textValue.GetString();
                    }

                    break;

                case "tool_use":
                    var id = block.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
                    var name = block.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                    {
                        throw new InferenceException($"Offering '{offeringId}' asked for a tool without an id or a name{Detail(body, connection)}.");
                    }

                    var arguments = "{}";
                    if (block.TryGetProperty("input", out var input))
                    {
                        arguments = input.ValueKind == JsonValueKind.String ? input.GetString() ?? "{}" : input.GetRawText();
                    }

                    calls.Add(new ToolCallRequest(id, name, arguments));
                    break;
            }
        }

        return (string.IsNullOrWhiteSpace(text) ? null : text, calls);
    }

    private static JsonDocument ParseAnswer(string offeringId, string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a Messages response.");
        }
    }

    /// <summary>
    /// Cost from Anthropic's <c>input_tokens</c> / <c>output_tokens</c> and the configured price. Null when either
    /// is missing, so the budget keeps the reservation instead of recording a cost that is too low.
    /// </summary>
    private static decimal? CostOf(string body, TokenPrice? price)
    {
        if (price is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object
            || Tokens(usage, "input_tokens") is not { } input
            || Tokens(usage, "output_tokens") is not { } output)
        {
            return null;
        }

        return ((input * price.InputUsdPerMillion) + (output * price.OutputUsdPerMillion)) / 1_000_000m;
    }

    private static int? Tokens(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : null;

    private static string Detail(string body, ProviderConnection connection)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "";
        }

        var detail = body;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error))
            {
                detail = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() ?? ""
                    : error.ToString();
            }
            else
            {
                return "";
            }
        }
        catch (JsonException)
        {
        }

        detail = string.Join(' ', Redact(detail, connection).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (detail.Length > MaxErrorDetail)
        {
            detail = detail[..MaxErrorDetail] + "…";
        }

        return detail.Length == 0 ? "" : ": " + detail;
    }

    private static string Redact(string text, ProviderConnection connection) =>
        text.Replace(connection.ApiKey, "[redacted]", StringComparison.Ordinal);
}
