using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Resources;

/// <summary>The snapshot to save, and what was asked for but left out.</summary>
public sealed record OfferingSnapshot(string Json, int Offerings, IReadOnlyList<string> Skipped);

/// <summary>
/// The only component that knows ModelLattice's contracts (ADR-0008). It turns its REST catalog into a local
/// snapshot, which is all selection and the gateway read, so a run does not depend on ModelLattice being up.
/// <para>
/// The environment says which offerings it uses and how good each is, because ModelLattice publishes no tier:
/// <c>{ "offerings": { "OpenRouter/openai/gpt-x": "advanced" }, "apiKeyEnv": { "OpenRouter": "OPENROUTER_API_KEY" } }</c>.
/// A model's developer is taken as its family: two models of one developer are not independent judges.
/// </para>
/// </summary>
public static class ModelLatticeAdapter
{
    public static async Task<OfferingSnapshot> SnapshotAsync(
        HttpClient http, Uri baseUrl, string selectionJson, TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(selectionJson);
        var (wanted, keys) = Selection(selectionJson);

        var root = baseUrl.AbsoluteUri.TrimEnd('/');
        var offerings = await GetAsync(http, root + "/v1/offerings", cancellationToken).ConfigureAwait(false);
        var models = await GetAsync(http, root + "/v1/models", cancellationToken).ConfigureAwait(false);
        var developers = Items(models).ToDictionary(model => Text(model, "id") ?? "", model => Text(model, "developer_id"), StringComparer.Ordinal);
        var listed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var offering in Items(offerings))
        {
            listed[Text(offering, "provider_name") + "/" + Text(offering, "provider_model_name")] = offering;
        }

        var snapshot = new JsonObject();
        var skipped = new List<string>();
        foreach (var (name, tier) in wanted)
        {
            if (!listed.TryGetValue(name, out var offering))
            {
                skipped.Add($"'{name}' is not in ModelLattice's catalog");
                continue;
            }

            if (Text(offering, "lifecycle") == "deprecated")
            {
                skipped.Add($"'{name}' is deprecated");
                continue;
            }

            var provider = Text(offering, "provider_name")!;
            var connection = Object(offering, "connection");
            var developer = developers.GetValueOrDefault(Text(offering, "model_id") ?? "");
            var limitsObject = Object(offering, "limits");
            var window = limitsObject is { } limits && limits.TryGetProperty("max_context_tokens", out var size)
                && size.TryGetInt64(out var tokens) ? tokens : (long?)null;
            var maxOutput = limitsObject is { } outputLimits && outputLimits.TryGetProperty("max_output_tokens", out var maxOutputElement)
                && maxOutputElement.TryGetInt64(out var outputTokens) && outputTokens > 0 ? outputTokens : (long?)null;
            if (developer is null || window is null)
            {
                skipped.Add($"'{name}' has no {(developer is null ? "developer" : "context window")} listed");
                continue;
            }

            // The gateway speaks OpenAI-compatible chat completions with a bearer key, so only those can be called.
            if (connection is not { } where || Text(where, "api_base_url") is not { } apiBaseUrl || Text(where, "model_id") is not { } modelId
                || Text(where, "auth_scheme")?.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase) != true)
            {
                skipped.Add($"'{name}' is not reachable through an OpenAI-compatible endpoint");
                continue;
            }

            if (!keys.TryGetValue(provider, out var keyVariable))
            {
                skipped.Add($"'{name}' needs \"apiKeyEnv\" for provider '{provider}'");
                continue;
            }

            var capabilities = new JsonArray();
            if (Object(offering, "api_features") is { } features)
            {
                if (True(features, "tool_calling"))
                {
                    capabilities.Add("toolUse");
                }

                if (True(features, "json_schema_output"))
                {
                    capabilities.Add("structuredOutput");
                }
            }

            var prices = await GetAsync(http, $"{root}/v1/offerings/{Uri.EscapeDataString(Text(offering, "id") ?? "")}/prices", cancellationToken).ConfigureAwait(false);
            var entry = new JsonObject
            {
                ["modelFamily"] = developer,
                ["provider"] = provider,
                ["tier"] = tier,
                ["contextWindow"] = window.Value,
                ["capabilities"] = capabilities,
                ["apiBaseUrl"] = apiBaseUrl,
                ["modelId"] = modelId,
                ["apiKeyEnv"] = keyVariable,
            };
            if (maxOutput is { } capped)
            {
                entry["maxOutputTokens"] = capped;
            }
            // Half a price would under-count every call, so both or neither.
            if (Price(prices, "input_token") is { } input && Price(prices, "output_token") is { } output)
            {
                entry["usdPerMillionInputTokens"] = input;
                entry["usdPerMillionOutputTokens"] = output;
            }

            // ModelLattice names the chain fallback_chain; the local projection uses fallbackChain (ADR-0048).
            if (offering.TryGetProperty("fallback_chain", out var chain) && chain.ValueKind == JsonValueKind.Array)
            {
                var local = new JsonArray();
                foreach (var item in chain.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        local.Add(item.GetString()!.Trim());
                    }
                }

                if (local.Count > 0)
                {
                    entry["fallbackChain"] = local;
                }
            }

            snapshot[name] = entry;
        }

        if (snapshot.Count == 0)
        {
            throw new OfferingCatalogException("no offering could be taken from ModelLattice: " + string.Join("; ", skipped));
        }

        var taken = (clock ?? TimeProvider.System).GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var json = new JsonObject
        {
            ["version"] = "modellattice@" + taken,
            ["source"] = root,
            ["offerings"] = snapshot,
        };
        return new OfferingSnapshot(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), snapshot.Count, skipped);
    }

    private static (List<(string Name, string Tier)> Wanted, Dictionary<string, string> Keys) Selection(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var wanted = document.RootElement.GetProperty("offerings").EnumerateObject()
                .Select(entry => (entry.Name, Tier: entry.Value.GetString() ?? ""))
                .ToList();
            var keys = document.RootElement.GetProperty("apiKeyEnv").EnumerateObject()
                .ToDictionary(entry => entry.Name, entry => entry.Value.GetString() ?? "", StringComparer.Ordinal);
            var unknown = wanted.FirstOrDefault(entry => !OfferingCatalog.Tiers.Contains(entry.Tier));
            if (unknown.Name is not null)
            {
                throw new OfferingCatalogException($"'{unknown.Name}' needs a tier: one of {string.Join(", ", OfferingCatalog.Tiers)}");
            }

            return (wanted, keys);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new OfferingCatalogException("the selection file needs an \"offerings\" object of tiers and an \"apiKeyEnv\" object");
        }
    }

    private static async Task<JsonElement> GetAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new OfferingCatalogException($"ModelLattice answered {(int)response.StatusCode} for {url}");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return document.RootElement.Clone();
        }
        catch (HttpRequestException ex)
        {
            throw new OfferingCatalogException($"ModelLattice could not be reached: {ex.Message}");
        }
        catch (JsonException)
        {
            throw new OfferingCatalogException($"ModelLattice did not answer with JSON for {url}");
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array ? list.EnumerateArray()
        : list.ValueKind == JsonValueKind.Object && list.TryGetProperty("items", out var items) ? items.EnumerateArray()
        : throw new OfferingCatalogException("ModelLattice did not answer with a list");

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonElement? Object(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static bool True(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The current, known USD price per million tokens of one kind.</summary>
    private static decimal? Price(JsonElement prices, string type) => Items(prices)
        .Where(price => Text(price, "price_type") == type && Text(price, "unit") == "per_1m_tokens"
            && Text(price, "currency") == "USD" && Text(price, "state") == "known" && Text(price, "effective_to") is null)
        .Select(price => price.TryGetProperty("amount", out var amount) && amount.ValueKind == JsonValueKind.Number ? amount.GetDecimal() : (decimal?)null)
        .FirstOrDefault();
}
