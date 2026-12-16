using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentOS.Gateways.Inference;

/// <summary>
/// Where one offering is served: the provider's API base URL and its own model id (the two
/// fields ModelLattice reports as an offering's connection), and the API key. Only the gateway
/// holds the key (ADR-0015), and <see cref="ToString"/> never shows it.
/// <see cref="Price"/> is optional; without it a call reports no cost.
/// </summary>
public sealed class ProviderConnection
{
    public ProviderConnection(Uri apiBaseUrl, string modelId, string apiKey, TokenPrice? price = null)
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

        ApiBaseUrl = apiBaseUrl;
        ModelId = modelId;
        ApiKey = apiKey;
        Price = price;
    }

    public TokenPrice? Price { get; }

    public Uri ApiBaseUrl { get; }

    public string ModelId { get; }

    internal string ApiKey { get; }

    public override string ToString() => $"{ModelId} at {ApiBaseUrl}";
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
        if (!_connections.TryGetValue(request.OfferingId, out var connection))
        {
            throw new InferenceException($"No provider connection for offering '{request.OfferingId}'.");
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(connection))
        {
            Content = JsonContent.Create(
                new ChatRequest(connection.ModelId, [new ChatMessage("system", request.Instruction), new ChatMessage("user", request.InputText)]),
                options: Json),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);

        try
        {
            using var response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InferenceException(
                    $"Offering '{request.OfferingId}' failed: the provider answered {(int)response.StatusCode}{Detail(body, connection)}.");
            }

            var content = TextOf(body);
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new InferenceException($"Offering '{request.OfferingId}' returned no text{Detail(body, connection)}.");
            }

            return new InferenceResponse(request.OfferingId, content, CostOf(body, connection.Price));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new InferenceException($"Offering '{request.OfferingId}' timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new InferenceException($"Offering '{request.OfferingId}' could not be reached: {Redact(ex.Message, connection)}");
        }
        catch (JsonException)
        {
            throw new InferenceException($"Offering '{request.OfferingId}' answered with something other than a chat completion.");
        }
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
