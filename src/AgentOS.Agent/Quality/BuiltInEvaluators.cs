using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentOS.Agent.Quality;

/// <summary>A built-in evaluator's score on a subject, with its rationale and evidence.</summary>
public sealed record BuiltInScore(decimal Score, string Rationale, IReadOnlyList<string> Evidence);

/// <summary>
/// A deterministic evaluator shipped with the runtime (ADR-0044 decision 4). It is the runtime's own code, so it needs no sandbox;
/// a deployment binds a declared evaluator to it by name.
/// </summary>
public interface IBuiltInEvaluator
{
    string Name { get; }

    /// <summary>Why the settings a deployment gives are not usable, or null when they are.</summary>
    string? CheckSettings(IReadOnlyDictionary<string, JsonElement> settings);

    /// <summary>Scores <paramref name="subject"/>. <paramref name="arguments"/> are the criterion's other arguments, in order.</summary>
    BuiltInScore Score(string subject, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, JsonElement> settings);
}

public static class BuiltInEvaluators
{
    public static IReadOnlyDictionary<string, IBuiltInEvaluator> All { get; } = new IBuiltInEvaluator[]
    {
        new CitationCoverage(),
        new MaxLength(),
        new ContainsAll(),
    }.ToDictionary(evaluator => evaluator.Name, StringComparer.Ordinal);

    /// <summary>The share of the subject's factual sentences that cite a valid finding id (the former citation gate).</summary>
    private sealed class CitationCoverage : IBuiltInEvaluator
    {
        public string Name => "citation-coverage";

        public string? CheckSettings(IReadOnlyDictionary<string, JsonElement> settings)
        {
            try
            {
                _ = IdPattern(settings);
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return "citation-coverage \"idPattern\" must be a non-empty, non-backtracking regular expression for the id inside the brackets";
            }
        }

        public BuiltInScore Score(string subject, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, JsonElement> settings)
        {
            ArgumentNullException.ThrowIfNull(subject);
            var pattern = IdPattern(settings);
            var ids = CitationCheck.ValidIds(arguments, pattern);
            var check = CitationCheck.Evaluate(subject, ids, pattern);
            var evidence = check.Uncited.Take(5).Select(sentence => "Uncited: " + sentence)
                .Append("Valid finding ids: " + (ids.Count == 0 ? "none" : string.Join(", ", ids)))
                .ToArray();
            if (check.Factual == 0)
            {
                return new BuiltInScore(0m, "The draft has no factual sentence to check.", evidence);
            }

            var cited = check.Factual - check.Uncited.Count;
            return new BuiltInScore(
                decimal.Round((decimal)cited / check.Factual, 4),
                $"{cited} of {check.Factual} factual sentences cite a valid finding id.",
                evidence);
        }

        private static Regex IdPattern(IReadOnlyDictionary<string, JsonElement> settings)
        {
            if (!settings.TryGetValue("idPattern", out var value))
            {
                return CitationCheck.DefaultIdPattern;
            }

            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } pattern || string.IsNullOrWhiteSpace(pattern))
            {
                throw new ArgumentException("Expected a non-empty pattern.", nameof(settings));
            }

            return CitationCheck.CompileIdPattern(pattern);
        }
    }

    /// <summary>1 when the subject is within <c>chars</c> characters, otherwise the limit's share of its length.</summary>
    private sealed class MaxLength : IBuiltInEvaluator
    {
        public string Name => "max-length";

        public string? CheckSettings(IReadOnlyDictionary<string, JsonElement> settings) =>
            Chars(settings) is null ? "max-length needs \"chars\", a positive whole number" : null;

        public BuiltInScore Score(string subject, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, JsonElement> settings)
        {
            var limit = Chars(settings)!.Value;
            var score = subject.Length <= limit ? 1m : decimal.Round((decimal)limit / subject.Length, 4);
            return new BuiltInScore(score, $"The subject is {subject.Length} characters; the limit is {limit}.",
                [$"Length {subject.Length.ToString(CultureInfo.InvariantCulture)} of at most {limit.ToString(CultureInfo.InvariantCulture)}"]);
        }

        private static int? Chars(IReadOnlyDictionary<string, JsonElement> settings) =>
            settings.TryGetValue("chars", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var chars) && chars > 0
                ? chars
                : null;
    }

    /// <summary>The share of the named <c>terms</c> that the subject contains, ignoring case.</summary>
    private sealed class ContainsAll : IBuiltInEvaluator
    {
        public string Name => "contains-all";

        public string? CheckSettings(IReadOnlyDictionary<string, JsonElement> settings) =>
            Terms(settings) is { Count: > 0 } ? null : "contains-all needs \"terms\", a list of words or phrases";

        public BuiltInScore Score(string subject, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, JsonElement> settings)
        {
            var terms = Terms(settings)!;
            var missing = terms.Where(term => !subject.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            return new BuiltInScore(
                decimal.Round((decimal)(terms.Count - missing.Length) / terms.Count, 4),
                $"{terms.Count - missing.Length} of {terms.Count} required terms are present.",
                missing.Select(term => "Missing: " + term).ToArray());
        }

        private static IReadOnlyList<string>? Terms(IReadOnlyDictionary<string, JsonElement> settings) =>
            settings.TryGetValue("terms", out var value) && value.ValueKind == JsonValueKind.Array
                && value.EnumerateArray().All(term => term.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(term.GetString()))
                ? value.EnumerateArray().Select(term => term.GetString()!).ToArray()
                : null;
    }
}
