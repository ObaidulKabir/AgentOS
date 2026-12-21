using System.Text.RegularExpressions;

namespace AgentOS.Agent;

/// <summary>What the citation check found in a draft. <see cref="Uncited"/> lists the factual sentences without a valid citation.</summary>
public sealed record CitationResult(bool Passed, int Factual, IReadOnlyList<string> Uncited);

/// <summary>
/// The deterministic criterion of a brief's acceptance contract (ADR-0031: cheapest first). Findings carry ids such as
/// <c>[c1]</c>. Every factual sentence of the draft must cite at least one of them. A factual sentence is any non-empty
/// line that is not a heading, split at sentence ends. A draft with no factual sentence fails.
/// </summary>
public static class CitationCheck
{
    internal static readonly Regex DefaultIdPattern = CompileIdPattern(@"c\d+");

    private static readonly Regex BracketedId = new(@"\[([^\[\]\r\n]+)\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant);

    /// <summary>The ids the findings define, in order of appearance.</summary>
    public static IReadOnlyList<string> ValidIds(string findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return ValidIds([findings], DefaultIdPattern);
    }

    public static CitationResult Evaluate(string draft, string findings)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(findings);
        return Evaluate(draft, ValidIds(findings), DefaultIdPattern);
    }

    // The deployment sets the form of the whole id, not its brackets. Matching cannot backtrack on model output.
    internal static Regex CompileIdPattern(string pattern) =>
        new(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static IReadOnlyList<string> ValidIds(IEnumerable<string> findings, Regex idPattern) =>
        findings.SelectMany(text => Ids(text, idPattern)).Distinct(StringComparer.Ordinal).ToArray();

    internal static CitationResult Evaluate(string draft, IReadOnlyList<string> validIds, Regex idPattern)
    {
        var valid = validIds.ToHashSet(StringComparer.Ordinal);
        var factual = Sentences(draft);
        var uncited = factual
            .Where(sentence => !Ids(sentence, idPattern).Any(valid.Contains))
            .ToArray();
        return new CitationResult(factual.Count > 0 && uncited.Length == 0, factual.Count, uncited);
    }

    private static IEnumerable<string> Ids(string text, Regex idPattern) =>
        BracketedId.Matches(text).Select(match => match.Groups[1].Value).Where(id => idPattern.IsMatch(id));

    private static List<string> Sentences(string draft)
    {
        var sentences = new List<string>();
        foreach (var line in draft.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
            {
                continue;
            }

            foreach (var part in SentenceEnd.Split(text))
            {
                if (part.Trim() is { Length: > 0 } sentence)
                {
                    sentences.Add(sentence);
                }
            }
        }

        return sentences;
    }
}
