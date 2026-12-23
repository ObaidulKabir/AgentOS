using System.Collections.Concurrent;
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
/// It streams with <c>stream: true</c> (ADR-0057): the events are put back together into the response a call without streaming gets,
/// so the answer, its tool calls, its cost and its token counts are the same either way.
/// </summary>
public sealed class AnthropicMessagesInferenceGateway : IInferenceGateway
{
    private const int MaxErrorDetail = 300;
    private const int DefaultMaxTokens = 8192;
    private const string AnthropicVersion = "2023-06-01";

    private readonly Dictionary<string, ProviderConnection> _connections;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, bool> _noStreaming = new(StringComparer.Ordinal);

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
        var body = await PostAsync(request.OfferingId, connection, CompletionPayload(connection, request), cancellationToken).ConfigureAwait(false);
        return CompletionOf(request.OfferingId, body, connection);
    }

    public async Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = Connection(request.OfferingId);
        var body = await PostAsync(request.OfferingId, connection, TurnPayload(connection, request), cancellationToken).ConfigureAwait(false);
        return TurnOf(request.OfferingId, body, connection);
    }

    /// <summary>
    /// <see cref="CompleteAsync"/>, streamed: <paramref name="onText"/> gets the text as the provider writes it. An offering whose provider
    /// (or a proxy in front of it) refuses streaming is asked again without it, then no longer asked to stream.
    /// </summary>
    public async Task<InferenceResponse> StreamAsync(InferenceRequest request, Action<string> onText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onText);
        var connection = Connection(request.OfferingId);
        var (body, streamed) = await StreamPostAsync(request.OfferingId, connection, CompletionPayload(connection, request), onText, cancellationToken).ConfigureAwait(false);
        var response = body is null
            ? await CompleteAsync(request, cancellationToken).ConfigureAwait(false)
            : CompletionOf(request.OfferingId, body, connection);
        if (!streamed)
        {
            onText(response.Content);
        }

        return response;
    }

    /// <summary><see cref="CompleteTurnAsync"/>, streamed. Only text content is reported; tool input is not (ADR-0057, decision 3).</summary>
    public async Task<TurnResponse> StreamTurnAsync(TurnRequest request, Action<string> onText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onText);
        var connection = Connection(request.OfferingId);
        var (body, streamed) = await StreamPostAsync(request.OfferingId, connection, TurnPayload(connection, request), onText, cancellationToken).ConfigureAwait(false);
        var response = body is null
            ? await CompleteTurnAsync(request, cancellationToken).ConfigureAwait(false)
            : TurnOf(request.OfferingId, body, connection);
        if (!streamed && response.Content is { Length: > 0 } content)
        {
            onText(content);
        }

        return response;
    }

    private static JsonObject CompletionPayload(ProviderConnection connection, InferenceRequest request) => new()
    {
        ["model"] = connection.ModelId,
        ["max_tokens"] = connection.MaxOutputTokens ?? DefaultMaxTokens,
        ["system"] = request.Instruction,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = request.InputText }),
    };

    private InferenceResponse CompletionOf(string offeringId, string body, ProviderConnection connection)
    {
        var (content, calls) = AnswerOf(offeringId, body, connection);
        if (calls.Count > 0)
        {
            throw new InferenceException($"Offering '{offeringId}' asked for a tool on a plain completion{Detail(body, connection)}.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InferenceException($"Offering '{offeringId}' returned no text{Detail(body, connection)}.");
        }

        var usage = ReportedTokenUsage.Read(body, "input_tokens", "output_tokens");
        return new InferenceResponse(offeringId, content, ReportedTokenUsage.Cost(usage.Input, usage.Output, connection.Price), usage.Input, usage.Output);
    }

    private static JsonObject TurnPayload(ProviderConnection connection, TurnRequest request)
    {
        var (system, messages) = ToAnthropicMessages(request.Messages);
        var payload = new JsonObject
        {
            ["model"] = connection.ModelId,
            ["max_tokens"] = connection.MaxOutputTokens ?? DefaultMaxTokens,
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

        return payload;
    }

    private TurnResponse TurnOf(string offeringId, string body, ProviderConnection connection)
    {
        var (content, calls) = AnswerOf(offeringId, body, connection);
        if (content is null && calls.Count == 0)
        {
            throw new InferenceException($"Offering '{offeringId}' returned neither text nor a tool request{Detail(body, connection)}.");
        }

        var usage = ReportedTokenUsage.Read(body, "input_tokens", "output_tokens");
        return new TurnResponse(offeringId, content, calls, ReportedTokenUsage.Cost(usage.Input, usage.Output, connection.Price), usage.Input, usage.Output);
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

    /// <summary>
    /// Sends one streamed Messages request and puts its events back together into the body a call without streaming gets.
    /// Body null: streaming was refused, so ask again without it. Streamed false: a plain body came back, whose text was not reported.
    /// A stream that ends before <c>message_stop</c>, or an <c>overloaded_error</c> or <c>api_error</c> event, is a transport failure.
    /// </summary>
    private async Task<(string? Body, bool Streamed)> StreamPostAsync(
        string offeringId, ProviderConnection connection, JsonObject payload, Action<string> onText, CancellationToken cancellationToken)
    {
        if (_noStreaming.ContainsKey(offeringId))
        {
            return (null, false);
        }

        payload["stream"] = true;
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(connection))
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.TryAddWithoutValidation("x-api-key", connection.ApiKey);
        message.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // With headers-first reading, HttpClient's timeout stops at the headers, so the whole call gets the same limit here.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_http.Timeout != Timeout.InfiniteTimeSpan)
        {
            limit.CancelAfter(_http.Timeout);
        }

        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                if (ServerSentEvents.IsStreamingRefusal(code, error))
                {
                    _noStreaming[offeringId] = true;
                    return (null, false);
                }

                throw new InferenceException(
                    $"Offering '{offeringId}' failed: the provider answered {code}{Detail(error, connection)}.",
                    isTransportFailure: code >= 500);
            }

            if (!ServerSentEvents.IsEventStream(response))
            {
                return (await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false), false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            return (await AssembleAsync(offeringId, connection, stream, onText, limit.Token).ConfigureAwait(false), true);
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
        catch (IOException)
        {
            throw new InferenceException($"Offering '{offeringId}' broke off its stream before the answer was complete.", isTransportFailure: true);
        }
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a Messages response.");
        }
    }

    /// <summary>Reads the events of a streamed Messages response and returns them as one Messages response body.</summary>
    private static async Task<string> AssembleAsync(
        string offeringId, ProviderConnection connection, Stream stream, Action<string> onText, CancellationToken cancellationToken)
    {
        var blocks = new SortedDictionary<int, StreamedBlock>();
        string? stopReason = null;
        int? inputTokens = null;
        int? outputTokens = null;
        var done = false;
        await foreach (var sent in ServerSentEvents.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            using var document = JsonDocument.Parse(sent.Data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("An event is not an object.");
            }

            var type = root.TryGetProperty("type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String ? typeValue.GetString() : sent.Name;
            switch (type)
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var started) && started.ValueKind == JsonValueKind.Object
                        && started.TryGetProperty("usage", out var startUsage))
                    {
                        inputTokens = Count(startUsage, "input_tokens") ?? inputTokens;
                        outputTokens = Count(startUsage, "output_tokens") ?? outputTokens;
                    }

                    break;

                case "content_block_start":
                    if (root.TryGetProperty("content_block", out var opened) && opened.ValueKind == JsonValueKind.Object)
                    {
                        var block = new StreamedBlock(
                            opened.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() ?? "" : "",
                            Text(opened, "id"),
                            Text(opened, "name"));
                        block.Text.Append(Text(opened, "text"));
                        blocks[IndexOf(root, blocks.Count)] = block;
                    }

                    break;

                case "content_block_delta":
                    if (blocks.TryGetValue(IndexOf(root, -1), out var open)
                        && root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        switch (Text(delta, "type"))
                        {
                            case "text_delta" when Text(delta, "text") is { Length: > 0 } written:
                                open.Text.Append(written);
                                if (open.Type == "text")
                                {
                                    onText(written);
                                }

                                break;
                            case "input_json_delta":
                                open.Input.Append(Text(delta, "partial_json"));
                                break;
                        }
                    }

                    break;

                case "message_delta":
                    if (root.TryGetProperty("delta", out var change) && change.ValueKind == JsonValueKind.Object && Text(change, "stop_reason") is { Length: > 0 } reason)
                    {
                        stopReason = reason;
                    }

                    if (root.TryGetProperty("usage", out var deltaUsage))
                    {
                        // Output tokens here are the total so far, not an increment.
                        inputTokens = Count(deltaUsage, "input_tokens") ?? inputTokens;
                        outputTokens = Count(deltaUsage, "output_tokens") ?? outputTokens;
                    }

                    break;

                case "message_stop":
                    done = true;
                    break;

                case "error":
                    var errorType = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? Text(error, "type") : null;
                    throw new InferenceException(
                        $"Offering '{offeringId}' failed while streaming{Detail(sent.Data, connection)}.",
                        isTransportFailure: errorType is "overloaded_error" or "api_error");
            }

            if (done)
            {
                break;
            }
        }

        if (!done)
        {
            throw new InferenceException($"Offering '{offeringId}' broke off its stream before the answer was complete.", isTransportFailure: true);
        }

        var content = new JsonArray();
        foreach (var block in blocks.Values)
        {
            switch (block.Type)
            {
                case "text":
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = block.Text.ToString() });
                    break;
                case "tool_use":
                    var input = block.Input.Length == 0 ? "{}" : block.Input.ToString();
                    JsonNode? parsed;
                    try
                    {
                        parsed = JsonNode.Parse(input);
                    }
                    catch (JsonException)
                    {
                        parsed = JsonValue.Create(input);
                    }

                    content.Add(new JsonObject { ["type"] = "tool_use", ["id"] = block.Id, ["name"] = block.Name, ["input"] = parsed });
                    break;
            }
        }

        var body = new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = content, ["stop_reason"] = stopReason };
        if (inputTokens is not null || outputTokens is not null)
        {
            var usage = new JsonObject();
            if (inputTokens is { } input)
            {
                usage["input_tokens"] = input;
            }

            if (outputTokens is { } output)
            {
                usage["output_tokens"] = output;
            }

            body["usage"] = usage;
        }

        return body.ToJsonString();
    }

    private static int IndexOf(JsonElement root, int fallback) =>
        root.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var at) ? at : fallback;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Count(JsonElement usage, string name) =>
        usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var count) && count >= 0 ? count : null;

    private sealed class StreamedBlock(string type, string? id, string? name)
    {
        public string Type { get; } = type;

        public string? Id { get; } = id;

        public string? Name { get; } = name;

        public StringBuilder Text { get; } = new();

        public StringBuilder Input { get; } = new();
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

        if (root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String && stop.GetString() == "max_tokens")
        {
            throw AnswerLimit.Exceeded(offeringId, connection);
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
