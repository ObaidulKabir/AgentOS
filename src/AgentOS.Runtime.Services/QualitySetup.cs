using System.Text.Json;
using AgentOS.Resources;

namespace AgentOS.Runtime.Services;

public sealed class QualitySetupException(string message) : Exception(message);

/// <summary>A declared evaluator bound to a built-in, with the settings the built-in needs (ADR-0044 decision 4).</summary>
public sealed record EvaluatorBinding(string BuiltIn, IReadOnlyDictionary<string, JsonElement> Settings);

/// <summary>
/// What a deployment gives its quality engine (ADR-0044): which built-in runs each declared deterministic evaluator, the
/// calibration record of each model evaluator (the 95% lower bound of its measured agreement), and the offerings a model
/// evaluator may be chosen from, with their model families.
/// </summary>
public sealed record QualitySetup(
    IReadOnlyDictionary<string, EvaluatorBinding> Evaluators,
    IReadOnlyDictionary<string, decimal> Calibration,
    OfferingCatalog? Offerings = null)
{
    public static QualitySetup Empty { get; } = new(new Dictionary<string, EvaluatorBinding>(), new Dictionary<string, decimal>());

    /// <summary>
    /// Reads <c>{ "evaluators": { "&lt;Evaluator&gt;": { "builtin": "citation-coverage", ...settings } }, "calibration":
    /// { "&lt;Evaluator&gt;": { "agreementLowerBound": 0.9 } }, "version": "...", "offerings": { ... } }</c>. The offerings use the
    /// offerings file format, so one file can hold both. Every section is optional.
    /// <c>citation-coverage</c> combines findings from all arguments after the subject. Set its optional
    /// <c>"idPattern": "[io]\\d+"</c> to recognize ids such as <c>[i1]</c> and <c>[o1]</c>; the non-backtracking
    /// regular expression matches the whole id inside the brackets. The default still recognizes <c>[c1]</c> and so on.
    /// </summary>
    public static QualitySetup Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new QualitySetupException($"the quality file is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new QualitySetupException("the quality file must be a JSON object");
            }

            var evaluators = new Dictionary<string, EvaluatorBinding>(StringComparer.Ordinal);
            if (root.TryGetProperty("evaluators", out var bound))
            {
                if (bound.ValueKind != JsonValueKind.Object)
                {
                    throw new QualitySetupException("\"evaluators\" must be an object");
                }

                foreach (var entry in bound.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object
                        || !entry.Value.TryGetProperty("builtin", out var builtIn) || builtIn.ValueKind != JsonValueKind.String
                        || string.IsNullOrWhiteSpace(builtIn.GetString()))
                    {
                        throw new QualitySetupException($"evaluator '{entry.Name}' needs \"builtin\", the name of a built-in evaluator");
                    }

                    var settings = entry.Value.EnumerateObject()
                        .Where(setting => setting.Name != "builtin")
                        .ToDictionary(setting => setting.Name, setting => setting.Value.Clone(), StringComparer.Ordinal);
                    evaluators[entry.Name] = new EvaluatorBinding(builtIn.GetString()!, settings);
                }
            }

            var calibration = new Dictionary<string, decimal>(StringComparer.Ordinal);
            if (root.TryGetProperty("calibration", out var records))
            {
                if (records.ValueKind != JsonValueKind.Object)
                {
                    throw new QualitySetupException("\"calibration\" must be an object");
                }

                foreach (var entry in records.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object
                        || !entry.Value.TryGetProperty("agreementLowerBound", out var bound95) || bound95.ValueKind != JsonValueKind.Number
                        || !bound95.TryGetDecimal(out var agreement) || agreement is < 0m or > 1m)
                    {
                        throw new QualitySetupException($"calibration of '{entry.Name}' needs \"agreementLowerBound\", a number from 0 to 1");
                    }

                    calibration[entry.Name] = agreement;
                }
            }

            OfferingCatalog? offerings = null;
            if (root.TryGetProperty("offerings", out _))
            {
                try
                {
                    offerings = OfferingCatalog.Parse(json);
                }
                catch (OfferingCatalogException ex)
                {
                    throw new QualitySetupException(ex.Message);
                }
            }

            return new QualitySetup(evaluators, calibration, offerings);
        }
    }
}
