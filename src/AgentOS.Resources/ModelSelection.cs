using System.Globalization;
using System.Text.Json;

namespace AgentOS.Resources;

public sealed class OfferingCatalogException(string message) : Exception(message);

/// <summary>
/// What selection knows about one model offering: a local projection (ADR-0008), usually a snapshot taken from
/// ModelLattice. A null price means the price is not known.
/// </summary>
/// <param name="FallbackChain">
/// Other offering ids to try, in order, after a transport failure on this offering (ADR-0048).
/// Empty when none are declared.
/// </param>
public sealed record ModelOffering(
    string Id,
    string ModelFamily,
    string? Provider,
    string Tier,
    long ContextWindow,
    IReadOnlyList<string> Capabilities,
    decimal? InputUsdPerMillion,
    decimal? OutputUsdPerMillion,
    IReadOnlyList<string>? FallbackChain = null,
    long? MaxOutputTokens = null);

/// <summary>The environment's offerings and the version of that list, which every allocation records.</summary>
public sealed record OfferingCatalog(string Version, IReadOnlyList<ModelOffering> Offerings)
{
    public static readonly IReadOnlyList<string> Tiers = ["basic", "standard", "advanced", "premium"];

    /// <summary>
    /// Reads <c>{ "version": "...", "offerings": { "&lt;id&gt;": { "modelFamily", "tier", "contextWindow",
    /// "capabilities", "provider", "usdPerMillionInputTokens", "usdPerMillionOutputTokens" } } }</c>. Other fields are
    /// ignored, so one file can also hold the provider connections.
    /// </summary>
    public static OfferingCatalog Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new OfferingCatalogException($"the offerings file is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("offerings", out var offerings)
                || offerings.ValueKind != JsonValueKind.Object)
            {
                throw new OfferingCatalogException("the offerings file needs an \"offerings\" object");
            }

            var list = offerings.EnumerateObject().Select(entry => Offering(entry.Name, entry.Value)).ToList();
            if (list.Count == 0)
            {
                throw new OfferingCatalogException("the offerings file names no offering");
            }

            return new OfferingCatalog(Text(root, "version") ?? "unversioned", list);
        }
    }

    private static ModelOffering Offering(string id, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new OfferingCatalogException($"offering '{id}' must be an object");
        }

        var family = Text(entry, "modelFamily") ?? throw new OfferingCatalogException($"offering '{id}' needs \"modelFamily\"");
        var tier = Text(entry, "tier");
        if (tier is null || !Tiers.Contains(tier))
        {
            throw new OfferingCatalogException($"offering '{id}' needs \"tier\": one of {string.Join(", ", Tiers)}");
        }

        if (!entry.TryGetProperty("contextWindow", out var window) || window.ValueKind != JsonValueKind.Number
            || !window.TryGetInt64(out var tokens) || tokens <= 0)
        {
            throw new OfferingCatalogException($"offering '{id}' needs \"contextWindow\" as a number of tokens");
        }

        var capabilities = entry.TryGetProperty("capabilities", out var named) && named.ValueKind == JsonValueKind.Array
            ? named.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList()
            : [];
        return new ModelOffering(
            id, family, Text(entry, "provider"), tier, tokens, capabilities,
            Price(entry, "usdPerMillionInputTokens"), Price(entry, "usdPerMillionOutputTokens"),
            FallbackChain(entry, id), MaxOutput(entry, id));
    }

    /// <summary>Reads <c>fallbackChain</c> as an ordered list of other offering ids (ADR-0048).</summary>
    private static IReadOnlyList<string>? FallbackChain(JsonElement entry, string id)
    {
        if (!entry.TryGetProperty("fallbackChain", out var chain) && !entry.TryGetProperty("fallback_chain", out chain))
        {
            return null;
        }

        if (chain.ValueKind != JsonValueKind.Array)
        {
            throw new OfferingCatalogException($"offering '{id}' needs \"fallbackChain\" as an array of offering ids");
        }

        var list = new List<string>();
        foreach (var item in chain.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new OfferingCatalogException($"offering '{id}' needs \"fallbackChain\" as an array of offering ids");
            }

            var next = item.GetString()!.Trim();
            if (next == id || list.Contains(next, StringComparer.Ordinal))
            {
                continue;
            }

            list.Add(next);
        }

        return list.Count == 0 ? null : list;
    }

    /// <summary>Reads <c>maxOutputTokens</c> (or <c>max_output_tokens</c>) as a positive token count.</summary>
    private static long? MaxOutput(JsonElement entry, string id)
    {
        if (!entry.TryGetProperty("maxOutputTokens", out var value) && !entry.TryGetProperty("max_output_tokens", out value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var tokens) || tokens <= 0)
        {
            throw new OfferingCatalogException($"offering '{id}' needs \"maxOutputTokens\" as a positive number of tokens");
        }

        return tokens;
    }

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private static decimal? Price(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var price) && price >= 0
            ? price
            : null;
}

/// <summary>One line of an AOL <c>model</c> block. <see cref="Comparison"/> is what follows the name, if anything.</summary>
public sealed record ModelNeed(bool Required, string Name, string? Comparison);

/// <summary>
/// A model-judged criterion of a mandatory gate: what its evaluator needs, and how it must be independent of the
/// producer (null, "L1", "L2", "by modelFamily", "by provider" or "by human").
/// </summary>
public sealed record GateNeed(string Evaluator, string? Independence, IReadOnlyList<ModelNeed> Needs);

public sealed record ExcludedOffering(string OfferingId, string Reason);

public sealed record PlannedEvaluator(string Evaluator, IReadOnlyList<string> OfferingIds);

/// <summary>A choice and everything that led to it. <see cref="ChosenId"/> is null when nothing is feasible.</summary>
public sealed record ModelAllocation(
    string? ChosenId,
    IReadOnlyList<string> Candidates,
    IReadOnlyList<ExcludedOffering> Excluded,
    IReadOnlyList<PlannedEvaluator> EvaluatorPlan,
    string CatalogVersion,
    string Objective);

/// <summary>
/// Two-stage selection (ADR-0026): offerings that fail any requirement, or for which a mandatory gate would
/// have no independent evaluator, are excluded before anything is scored. A requirement that cannot be read
/// excludes rather than passes.
/// </summary>
public static class ModelSelector
{
    /// <summary>Stands in for expected cost of an accepted outcome, which needs estimates (ADR-0027, M5).</summary>
    public const string Objective = "lowest-listed-price/v1";

    public static ModelAllocation Select(OfferingCatalog catalog, IReadOnlyList<ModelNeed> needs, IReadOnlyList<GateNeed> gates)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(gates);

        var excluded = new List<ExcludedOffering>();
        var feasible = new List<(ModelOffering Offering, List<PlannedEvaluator> Plan)>();
        foreach (var offering in catalog.Offerings)
        {
            var reason = Unmet(offering, needs);
            var plan = new List<PlannedEvaluator>();
            foreach (var gate in gates)
            {
                if (reason is not null)
                {
                    break;
                }

                if (gate.Independence == "by human")
                {
                    continue;
                }

                var judges = catalog.Offerings
                    .Where(judge => Unmet(judge, gate.Needs) is null && Independent(offering, judge, gate.Independence))
                    .Select(judge => judge.Id)
                    .ToList();
                if (judges.Count == 0)
                {
                    var level = gate.Independence is null ? "" : $" that is independent ({gate.Independence}) of it";
                    reason = $"no offering can run evaluator '{gate.Evaluator}'{level}";
                }

                plan.Add(new PlannedEvaluator(gate.Evaluator, judges));
            }

            if (reason is null)
            {
                feasible.Add((offering, plan));
            }
            else
            {
                excluded.Add(new ExcludedOffering(offering.Id, reason));
            }
        }

        var ranked = feasible
            .OrderBy(entry => ListedPrice(entry.Offering) is null)
            .ThenBy(entry => ListedPrice(entry.Offering))
            .ThenBy(entry => entry.Offering.Id, StringComparer.Ordinal)
            .ToList();
        return new ModelAllocation(
            ranked.Count == 0 ? null : ranked[0].Offering.Id,
            ranked.Select(entry => entry.Offering.Id).ToList(),
            excluded,
            ranked.Count == 0 ? [] : ranked[0].Plan,
            catalog.Version,
            Objective);
    }

    /// <summary>Why an offering does not meet these needs, or null when it does (ADR-0026). The quality engine reuses it for judges.</summary>
    public static string? UnmetNeed(ModelOffering offering, IReadOnlyList<ModelNeed> needs) => Unmet(offering, needs);

    /// <summary>Whether a judge is independent of a producer at a level: null or L1, L2 or by modelFamily, by provider (ADR-0030).</summary>
    public static bool IsIndependent(ModelOffering producer, ModelOffering judge, string? level) => Independent(producer, judge, level);

    /// <summary>The listed price used to rank offerings; null when unknown.</summary>
    public static decimal? ListedPriceOf(ModelOffering offering) => ListedPrice(offering);

    private static decimal? ListedPrice(ModelOffering offering) => offering.InputUsdPerMillion + offering.OutputUsdPerMillion;

    private static bool Independent(ModelOffering producer, ModelOffering judge, string? level) => level switch
    {
        null or "L1" => true,
        "L2" or "by modelFamily" => judge.ModelFamily != producer.ModelFamily,
        "by provider" => producer.Provider is not null && judge.Provider is not null && judge.Provider != producer.Provider,
        _ => false,
    };

    private static string? Unmet(ModelOffering offering, IReadOnlyList<ModelNeed> needs)
    {
        foreach (var need in needs.Where(need => need.Required))
        {
            var comparison = need.Comparison?.Trim();
            var atLeast = comparison is not null && comparison.StartsWith(">=", StringComparison.Ordinal) ? comparison[2..].Trim() : null;
            bool? met = need.Name switch
            {
                "tier" => atLeast is not null && OfferingCatalog.Tiers.Contains(atLeast)
                    ? Rank(offering.Tier) >= Rank(atLeast)
                    : null,
                "contextWindow" => atLeast is not null && Tokens(atLeast) is { } tokens
                    ? offering.ContextWindow >= tokens
                    : null,
                _ => comparison is null ? offering.Capabilities.Contains(need.Name) : null,
            };
            var written = comparison is null ? need.Name : need.Name + " " + comparison;
            if (met is null)
            {
                return $"requirement '{written}' cannot be checked";
            }

            if (met == false)
            {
                return $"does not meet '{written}'";
            }
        }

        return null;
    }

    private static int Rank(string tier)
    {
        for (var i = 0; i < OfferingCatalog.Tiers.Count; i++)
        {
            if (OfferingCatalog.Tiers[i] == tier)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Reads "128k tokens", "1m tokens" or "4096".</summary>
    private static long? Tokens(string text)
    {
        var number = text.EndsWith("tokens", StringComparison.Ordinal) ? text[..^"tokens".Length].Trim() : text;
        var scale = 1L;
        if (number.EndsWith('k'))
        {
            (number, scale) = (number[..^1], 1_000);
        }
        else if (number.EndsWith('m') || number.EndsWith('M'))
        {
            (number, scale) = (number[..^1], 1_000_000);
        }

        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value * scale : null;
    }
}
