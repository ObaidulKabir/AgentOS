using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Inference;

/// <summary>
/// Which wire shape an offering's provider speaks. The connections file names it so a host can
/// route each offering to the matching adapter (ADR-0049).
/// </summary>
public enum InferenceAdapterKind
{
    /// <summary>OpenAI Chat Completions (OpenAI, OpenRouter, Azure OpenAI, Ollama, vLLM, …).</summary>
    OpenAiCompatible,

    /// <summary>Anthropic Messages API (<c>x-api-key</c> + <c>/v1/messages</c>).</summary>
    AnthropicMessages,
}

/// <summary>
/// Where one offering is served: the provider's API base URL and its own model id (the two
/// fields ModelLattice reports as an offering's connection), and the API key. Only the gateway
/// holds the key (ADR-0015), and <see cref="ToString"/> never shows it.
/// <see cref="Price"/> is optional; without it a call reports no cost.
/// <see cref="MaxOutputTokens"/> is optional; it is sent with every request, so one answer has a known upper cost.
/// <see cref="ReasoningEffort"/> is optional; it is sent with every request, so a model thinks less, or more, before it answers.
/// <see cref="Adapter"/> chooses which gateway speaks that provider's wire format.
/// </summary>
public sealed class ProviderConnection
{
    public ProviderConnection(
        Uri apiBaseUrl,
        string modelId,
        string apiKey,
        TokenPrice? price = null,
        InferenceAdapterKind adapter = InferenceAdapterKind.OpenAiCompatible,
        int? maxOutputTokens = null,
        string? reasoningEffort = null)
    {
        ArgumentNullException.ThrowIfNull(apiBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (!apiBaseUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("The API base URL must be absolute.", nameof(apiBaseUrl));
        }

        // The key travels in a header, so it never goes over plain http except to this machine
        // (a local Ollama or vLLM, or a test server).
        if (apiBaseUrl.Scheme != Uri.UriSchemeHttps && !(apiBaseUrl.Scheme == Uri.UriSchemeHttp && apiBaseUrl.IsLoopback))
        {
            throw new ArgumentException("The API base URL must use https, or http on this machine only.", nameof(apiBaseUrl));
        }

        if (adapter is not (InferenceAdapterKind.OpenAiCompatible or InferenceAdapterKind.AnthropicMessages))
        {
            throw new ArgumentOutOfRangeException(nameof(adapter));
        }

        if (maxOutputTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens), maxOutputTokens, "The output limit must be a positive number of tokens.");
        }

        if (reasoningEffort is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reasoningEffort);
            if (adapter != InferenceAdapterKind.OpenAiCompatible)
            {
                throw new ArgumentException("Only the OpenAI-compatible adapter sends a reasoning effort.", nameof(reasoningEffort));
            }
        }

        ApiBaseUrl = apiBaseUrl;
        ModelId = modelId;
        ApiKey = apiKey;
        Price = price;
        Adapter = adapter;
        MaxOutputTokens = maxOutputTokens;
        ReasoningEffort = reasoningEffort;
    }

    public TokenPrice? Price { get; }

    /// <summary>The most tokens one answer may have, or null to leave it to the adapter or the provider.</summary>
    public int? MaxOutputTokens { get; }

    /// <summary>How much the model thinks before it answers, in the provider's own words ("low", "high"), or null for its default.</summary>
    public string? ReasoningEffort { get; }

    public Uri ApiBaseUrl { get; }

    public string ModelId { get; }

    public InferenceAdapterKind Adapter { get; }

    internal string ApiKey { get; }

    public override string ToString() => $"{ModelId} at {ApiBaseUrl} ({Adapter})";
}

/// <summary>What the provider charges for one offering, in USD per million tokens.</summary>
public sealed record TokenPrice(decimal InputUsdPerMillion, decimal OutputUsdPerMillion);

/// <summary>
/// Calls an OpenAI-compatible Chat Completions endpoint (OpenAI, OpenRouter, Azure OpenAI, Ollama,
/// vLLM and others) for each offering it has a connection for. The instruction is the system
/// message and the input the user message. Every failure other than the caller's own cancellation
/// becomes an <see cref="InferenceException"/>, so a run that cannot reach the model stays
/// resumable instead of crashing. Safe for concurrent calls.
/// It streams with <c>stream: true</c> (ADR-0057): the chunks are put back together into the response a call without streaming gets,
/// so the answer, its tool calls, its cost and its token counts are the same either way.
/// </summary>
public sealed class OpenAiCompatibleInferenceGateway : IInferenceGateway
{
    private const int MaxErrorDetail = 300;

    private readonly Dictionary<string, ProviderConnection> _connections;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, bool> _noStreaming = new(StringComparer.Ordinal);

    /// <summary>
    /// An <see cref="HttpClient"/> for hosts. A long answer can take minutes, and HttpClient's
    /// 100-second default would cut it off and report it as a failed call.
    /// </summary>
    public static HttpClient CreateHttpClient() => new() { Timeout = TimeSpan.FromMinutes(5) };

    public OpenAiCompatibleInferenceGateway(IReadOnlyDictionary<string, ProviderConnection> connections, HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(http);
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

    /// <summary>
    /// <see cref="CompleteAsync"/>, streamed: <paramref name="onText"/> gets the text as the provider writes it. An offering whose provider
    /// refuses streaming is asked again without it, then no longer asked to stream; its text is then reported once.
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

    /// <summary><see cref="CompleteTurnAsync"/>, streamed. Only text content is reported; tool-call arguments are not (ADR-0057, decision 3).</summary>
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

    private static JsonObject CompletionPayload(ProviderConnection connection, InferenceRequest request) =>
        Payload(connection, new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = request.Instruction },
            new JsonObject { ["role"] = "user", ["content"] = request.InputText }));

    private InferenceResponse CompletionOf(string offeringId, string body, ProviderConnection connection)
    {
        string? content;
        try
        {
            content = TextOf(body);
        }
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a chat completion.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InferenceException($"Offering '{offeringId}' returned no text{Detail(body, connection)}.");
        }

        var usage = ReportedTokenUsage.Read(body, "prompt_tokens", "completion_tokens");
        return new InferenceResponse(offeringId, content, ReportedTokenUsage.Cost(usage.Input, usage.Output, connection.Price), usage.Input, usage.Output);
    }

    /// <summary>
    /// One turn of a conversation in which the model may ask for tools (ADR-0039 amendment). The answer is either
    /// text, or one or more tool requests, which the caller admits and answers before asking again.
    /// </summary>
    public async Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = Connection(request.OfferingId);
        var body = await PostAsync(request.OfferingId, connection, TurnPayload(connection, request), cancellationToken).ConfigureAwait(false);
        return TurnOf(request.OfferingId, body, connection);
    }

    private static JsonObject TurnPayload(ProviderConnection connection, TurnRequest request)
    {
        var payload = Payload(connection, new JsonArray(request.Messages.Select(ToJson).ToArray<JsonNode?>()));
        if (request.Tools.Count > 0)
        {
            payload["tools"] = new JsonArray(request.Tools.Select(tool => (JsonNode?)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.Parameters.DeepClone(),
                },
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

        var usage = ReportedTokenUsage.Read(body, "prompt_tokens", "completion_tokens");
        return new TurnResponse(offeringId, content, calls, ReportedTokenUsage.Cost(usage.Input, usage.Output, connection.Price), usage.Input, usage.Output);
    }

    private ProviderConnection Connection(string offeringId) =>
        _connections.TryGetValue(offeringId, out var connection)
            ? connection
            : throw new InferenceException($"No provider connection for offering '{offeringId}'.");

    private static JsonObject Payload(ProviderConnection connection, JsonArray messages)
    {
        var payload = new JsonObject { ["model"] = connection.ModelId, ["messages"] = messages };
        if (connection.MaxOutputTokens is { } limit)
        {
            payload[OutputLimitField(connection.ApiBaseUrl)] = limit;
        }

        if (connection.ReasoningEffort is { } effort)
        {
            payload["reasoning_effort"] = effort;
        }

        return payload;
    }

    /// <summary>
    /// OpenAI's and Azure OpenAI's reasoning models refuse <c>max_tokens</c>; other servers of this API
    /// (Ollama among them) may know only that name.
    /// </summary>
    private static string OutputLimitField(Uri baseUrl) =>
        baseUrl.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase)
        || baseUrl.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase)
            ? "max_completion_tokens"
            : "max_tokens";

    /// <summary>Sends one chat completion request and returns the provider's answer. Every failure becomes an <see cref="InferenceException"/>.</summary>
    private async Task<string> PostAsync(string offeringId, ProviderConnection connection, JsonObject payload, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(connection))
        {
            Content = new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);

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

            if (IsCutOff(body))
            {
                throw AnswerLimit.Exceeded(offeringId, connection);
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
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a chat completion.");
        }
    }

    /// <summary>
    /// Sends one streamed chat completion request and puts the chunks back together into the body a call without streaming gets.
    /// Body null: the provider refused streaming, so ask again without it. Streamed false: the provider answered with a plain body,
    /// whose text was not reported. A stream that ends before the answer does is a transport failure, so retry and fallback are those
    /// of any failed call (ADR-0048).
    /// </summary>
    private async Task<(string? Body, bool Streamed)> StreamPostAsync(
        string offeringId, ProviderConnection connection, JsonObject payload, Action<string> onText, CancellationToken cancellationToken)
    {
        if (_noStreaming.ContainsKey(offeringId))
        {
            return (null, false);
        }

        payload["stream"] = true;
        payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(connection))
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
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

            string body;
            var streamed = ServerSentEvents.IsEventStream(response);
            if (streamed)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                body = await AssembleAsync(offeringId, connection, stream, onText, limit.Token).ConfigureAwait(false);
            }
            else
            {
                body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            }

            if (IsCutOff(body))
            {
                throw AnswerLimit.Exceeded(offeringId, connection);
            }

            return (body, streamed);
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
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a chat completion.");
        }
    }

    /// <summary>Reads the chunks of a streamed chat completion and returns them as one chat completion body.</summary>
    private static async Task<string> AssembleAsync(
        string offeringId, ProviderConnection connection, Stream stream, Action<string> onText, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, StreamedToolCall>();
        string? finish = null;
        JsonNode? usage = null;
        var done = false;
        await foreach (var sent in ServerSentEvents.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            if (sent.Data.Trim() == "[DONE]")
            {
                done = true;
                break;
            }

            using var chunk = JsonDocument.Parse(sent.Data);
            var root = chunk.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("A chunk is not an object.");
            }

            if (root.TryGetProperty("error", out _))
            {
                // A provider that fails mid-answer (OpenRouter's upstream errors) says so in a chunk.
                throw new InferenceException($"Offering '{offeringId}' failed while streaming{Detail(sent.Data, connection)}.", isTransportFailure: true);
            }

            if (root.TryGetProperty("usage", out var reported) && reported.ValueKind == JsonValueKind.Object)
            {
                usage = JsonNode.Parse(reported.GetRawText());
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                if (delta.TryGetProperty("content", out var piece) && piece.ValueKind == JsonValueKind.String && piece.GetString() is { Length: > 0 } written)
                {
                    text.Append(written);
                    onText(written);
                }

                if (delta.TryGetProperty("tool_calls", out var requested) && requested.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in requested.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var index = part.TryGetProperty("index", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt32(out var i) ? i : calls.Count;
                        if (!calls.TryGetValue(index, out var call))
                        {
                            call = new StreamedToolCall();
                            calls[index] = call;
                        }

                        if (part.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } callId)
                        {
                            call.Id = callId;
                        }

                        if (part.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                        {
                            if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } callName)
                            {
                                call.Name = call.Name is null ? callName : call.Name + callName;
                            }

                            if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.String)
                            {
                                call.Arguments.Append(arguments.GetString());
                            }
                        }
                    }
                }
            }

            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                finish = reason.GetString();
            }
        }

        if (!done && finish is null)
        {
            throw new InferenceException($"Offering '{offeringId}' broke off its stream before the answer was complete.", isTransportFailure: true);
        }

        var message = new JsonObject { ["role"] = "assistant", ["content"] = text.Length > 0 ? text.ToString() : null };
        if (calls.Count > 0)
        {
            message["tool_calls"] = new JsonArray(calls.Values.Select(call => (JsonNode?)new JsonObject
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.Arguments.Length > 0 ? call.Arguments.ToString() : "{}",
                },
            }).ToArray());
        }

        var body = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finish }),
        };
        if (usage is not null)
        {
            body["usage"] = usage;
        }

        return body.ToJsonString();
    }

    private sealed class StreamedToolCall
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments { get; } = new();
    }

    /// <summary>The model stopped because it ran out of output tokens, so the answer is only part of one.</summary>
    private static bool IsCutOff(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0
            && choices[0].ValueKind == JsonValueKind.Object
            && choices[0].TryGetProperty("finish_reason", out var reason)
            && reason.ValueKind == JsonValueKind.String
            && reason.GetString() == "length";
    }

    private static JsonDocument ParseAnswer(string offeringId, string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a chat completion.");
        }
    }

    private static JsonObject ToJson(TurnMessage message)
    {
        var json = new JsonObject { ["role"] = message.Role, ["content"] = message.Content };
        if (message.ToolCalls is { Count: > 0 } calls)
        {
            json["tool_calls"] = new JsonArray(calls.Select(call => (JsonNode?)new JsonObject
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.ArgumentsJson },
            }).ToArray());
        }

        if (message.ToolCallId is not null)
        {
            json["tool_call_id"] = message.ToolCallId;
        }

        return json;
    }

    private (string? Content, IReadOnlyList<ToolCallRequest> Calls) AnswerOf(string offeringId, string body, ProviderConnection connection)
    {
        using var document = ParseAnswer(offeringId, body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0
            || !choices[0].TryGetProperty("message", out var answer) || answer.ValueKind != JsonValueKind.Object)
        {
            throw new InferenceException($"Offering '{offeringId}' answered with something other than a chat completion.");
        }

        string? content = answer.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        var calls = new List<ToolCallRequest>();
        if (answer.TryGetProperty("tool_calls", out var requested) && requested.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in requested.EnumerateArray())
            {
                var id = call.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
                var function = call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object ? fn : default;
                var name = function.ValueKind == JsonValueKind.Object && function.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String
                    ? nameValue.GetString() : null;
                var arguments = function.ValueKind == JsonValueKind.Object && function.TryGetProperty("arguments", out var argsValue) && argsValue.ValueKind == JsonValueKind.String
                    ? argsValue.GetString() : "{}";
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                {
                    throw new InferenceException($"Offering '{offeringId}' asked for a tool without an id or a name{Detail(body, connection)}.");
                }

                calls.Add(new ToolCallRequest(id, name, arguments ?? "{}"));
            }
        }

        return (string.IsNullOrWhiteSpace(content) ? null : content, calls);
    }

    private static Uri Endpoint(ProviderConnection connection) =>
        new(connection.ApiBaseUrl.AbsoluteUri.TrimEnd('/') + "/chat/completions");

    private static string? TextOf(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0
            && choices[0].TryGetProperty("message", out var answer)
            && answer.ValueKind == JsonValueKind.Object
            && answer.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        return null;
    }

    /// <summary>The provider's own error message when it sent one, shortened, and never with the key in it.</summary>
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
