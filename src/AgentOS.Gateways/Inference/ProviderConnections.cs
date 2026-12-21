using System.Text.Json;

namespace AgentOS.Gateways.Inference;

public sealed class ProviderConfigurationException(string message) : Exception(message);

/// <summary>
/// Reads an environment's provider connections (ADR-0008: a provider is configured per
/// environment): a JSON file mapping each offering id to the provider's API base URL, its model
/// id and the name of the environment variable that holds the key. The file never holds a key,
/// so it can be committed and shared. An offering may also give its price, as both
/// <c>usdPerMillionInputTokens</c> and <c>usdPerMillionOutputTokens</c>, so that calls report their cost,
/// an optional <c>maxOutputTokens</c>, the most tokens one answer may have,
/// an optional <c>reasoningEffort</c>, how much the model thinks before it answers (OpenAI-compatible adapter only),
/// and an optional <c>adapter</c> (<c>openai-compatible</c> by default, or <c>anthropic-messages</c>)
/// so a host routes the offering to the matching gateway (ADR-0049).
/// <code>
/// { "offerings": { "brief": { "apiBaseUrl": "https://openrouter.ai/api/v1",
///                             "modelId": "openai/gpt-4o-mini", "apiKeyEnv": "OPENROUTER_API_KEY" },
///                  "claude": { "adapter": "anthropic-messages",
///                             "apiBaseUrl": "https://api.anthropic.com/v1",
///                             "modelId": "claude-sonnet-4-5", "apiKeyEnv": "ANTHROPIC_API_KEY" } } }
/// </code>
/// </summary>
public static class ProviderConnections
{
    public static IReadOnlyDictionary<string, ProviderConnection> Parse(string json, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(environment);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ProviderConfigurationException($"provider connections are not valid JSON: {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("offerings", out var offerings)
                || offerings.ValueKind != JsonValueKind.Object)
            {
                throw new ProviderConfigurationException("provider connections need an \"offerings\" object");
            }

            var connections = new Dictionary<string, ProviderConnection>(StringComparer.Ordinal);
            foreach (var offering in offerings.EnumerateObject())
            {
                connections[offering.Name] = Connection(offering.Name, offering.Value, environment);
            }

            if (connections.Count == 0)
            {
                throw new ProviderConfigurationException("provider connections name no offering");
            }

            return connections;
        }
    }

    private static ProviderConnection Connection(string offering, JsonElement entry, Func<string, string?> environment)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new ProviderConfigurationException($"offering '{offering}' must be an object");
        }

        if (entry.TryGetProperty("apiKey", out _))
        {
            throw new ProviderConfigurationException(
                $"offering '{offering}' holds an API key; put the key in an environment variable and name it in \"apiKeyEnv\" instead");
        }

        var baseUrl = Text(entry, "apiBaseUrl", offering);
        var modelId = Text(entry, "modelId", offering);
        var keyVariable = Text(entry, "apiKeyEnv", offering);
        var key = environment(keyVariable);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ProviderConfigurationException($"offering '{offering}' needs the environment variable {keyVariable}, which is not set");
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            throw new ProviderConfigurationException($"offering '{offering}' has an apiBaseUrl that is not an absolute URL");
        }

        var price = Price(entry, offering);
        var adapter = Adapter(entry, offering);
        var maxOutputTokens = MaxOutputTokens(entry, offering);
        var reasoningEffort = ReasoningEffort(entry, offering, adapter);
        try
        {
            return new ProviderConnection(uri, modelId, key, price, adapter, maxOutputTokens, reasoningEffort);
        }
        catch (ArgumentException)
        {
            // Every other field was checked above; what remains is the scheme.
            throw new ProviderConfigurationException($"offering '{offering}' has an apiBaseUrl that must use https, or http on this machine only");
        }
    }

    private static InferenceAdapterKind Adapter(JsonElement entry, string offering)
    {
        if (!entry.TryGetProperty("adapter", out var value))
        {
            return InferenceAdapterKind.OpenAiCompatible;
        }

        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ProviderConfigurationException(
                $"offering '{offering}' needs \"adapter\" as \"openai-compatible\" or \"anthropic-messages\", or omit it");
        }

        return value.GetString()!.Trim() switch
        {
            "openai-compatible" => InferenceAdapterKind.OpenAiCompatible,
            "anthropic-messages" => InferenceAdapterKind.AnthropicMessages,
            _ => throw new ProviderConfigurationException(
                $"offering '{offering}' has an unknown adapter; use \"openai-compatible\" or \"anthropic-messages\""),
        };
    }

    private static int? MaxOutputTokens(JsonElement entry, string offering)
    {
        if (!entry.TryGetProperty("maxOutputTokens", out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var limit) && limit > 0
            ? limit
            : throw new ProviderConfigurationException($"offering '{offering}' needs \"maxOutputTokens\" as a positive whole number, or omit it");
    }

    /// <summary>The levels differ by model, so the provider judges the word itself.</summary>
    private static string? ReasoningEffort(JsonElement entry, string offering, InferenceAdapterKind adapter)
    {
        if (!entry.TryGetProperty("reasoningEffort", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ProviderConfigurationException($"offering '{offering}' needs \"reasoningEffort\" as a level its model supports, such as \"low\", or omit it");
        }

        return adapter == InferenceAdapterKind.OpenAiCompatible
            ? value.GetString()!.Trim()
            : throw new ProviderConfigurationException($"offering '{offering}' has a \"reasoningEffort\", which only the openai-compatible adapter sends; omit it");
    }

    private static TokenPrice? Price(JsonElement entry, string offering)
    {
        const string Input = "usdPerMillionInputTokens";
        const string Output = "usdPerMillionOutputTokens";
        var hasInput = entry.TryGetProperty(Input, out var input);
        var hasOutput = entry.TryGetProperty(Output, out var output);
        if (!hasInput && !hasOutput)
        {
            return null;
        }

        // Half a price would under-count every call, so it is refused rather than read as zero.
        return hasInput && hasOutput && Amount(input) is { } inputUsd && Amount(output) is { } outputUsd
            ? new TokenPrice(inputUsd, outputUsd)
            : throw new ProviderConfigurationException($"offering '{offering}' needs both \"{Input}\" and \"{Output}\" as non-negative numbers, or neither");

        static decimal? Amount(JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var amount) && amount >= 0 ? amount : null;
    }

    private static string Text(JsonElement entry, string name, string offering) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new ProviderConfigurationException($"offering '{offering}' needs \"{name}\"");
}
