using System.Net.Http.Headers;
using System.Net.Http.Json;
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
/// <see cref="Adapter"/> chooses which gateway speaks that provider's wire format.
/// </summary>
public sealed class ProviderConnection
{
    public ProviderConnection(
        Uri apiBaseUrl,
        string modelId,
        string apiKey,
        TokenPrice? price = null,
        InferenceAdapterKind adapter = InferenceAdapterKind.OpenAiCompatible)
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

        ApiBaseUrl = apiBaseUrl;
        ModelId = modelId;
        ApiKey = apiKey;
        Price = price;
        Adapter = adapter;
    }

    public TokenPrice? Price { get; }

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
/// </summary>
public sealed class OpenAiCompatibleInferenceGateway : IInferenceGateway
{
    private const int MaxErrorDetail = 300;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, ProviderConnection> _connections;
    private readonly HttpClient _http;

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
        var body = await PostAsync(
            request.OfferingId,
            connection,
            JsonContent.Create(
                new ChatRequest(connection.ModelId, [new ChatMessage("system", request.Instruction), new ChatMessage("user", request.InputText)]),
                options: Json),
            cancellationToken).ConfigureAwait(false);

        string? content;
        try
        {
            content = TextOf(body);
        }
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{request.OfferingId}' answered with something other than a chat completion.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InferenceException($"Offering '{request.OfferingId}' returned no text{Detail(body, connection)}.");
        }

        return new InferenceResponse(request.OfferingId, content, CostOf(body, connection.Price));
    }

    /// <summary>
    /// One turn of a conversation in which the model may ask for tools (ADR-0039 amendment). The answer is either
    /// text, or one or more tool requests, which the caller admits and answers before asking again.
    /// </summary>
    public async Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = Connection(request.OfferingId);
        var payload = new JsonObject
        {
            ["model"] = connection.ModelId,
            ["messages"] = new JsonArray(request.Messages.Select(ToJson).ToArray<JsonNode?>()),
        };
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

        var body = await PostAsync(
            request.OfferingId,
            connection,
            new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
            cancellationToken).ConfigureAwait(false);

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

    /// <summary>Sends one chat completion request and returns the provider's answer. Every failure becomes an <see cref="InferenceException"/>.</summary>
    private async Task<string> PostAsync(string offeringId, ProviderConnection connection, HttpContent content, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(connection)) { Content = content };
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

    /// <summary>
    /// The call's cost from the token counts the provider reports and the configured price. Null when either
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
            || Tokens(usage, "prompt_tokens") is not { } input
            || Tokens(usage, "completion_tokens") is not { } output)
        {
            return null;
        }

        return ((input * price.InputUsdPerMillion) + (output * price.OutputUsdPerMillion)) / 1_000_000m;
    }

    private static int? Tokens(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : null;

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

    private sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages);

    private sealed record ChatMessage(string Role, string Content);
}
