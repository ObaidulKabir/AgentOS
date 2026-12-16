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
    private static readonly Regex Citation = new(@"\[(c\d+)\]", RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant);

    /// <summary>The ids the findings define, in order of appearance.</summary>
    public static IReadOnlyList<string> ValidIds(string findings) =>
        Citation.Matches(findings).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();

    public static CitationResult Evaluate(string draft, string findings)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(findings);
        var valid = ValidIds(findings).ToHashSet(StringComparer.Ordinal);
        var factual = Sentences(draft);
        var uncited = factual
            .Where(sentence => !Citation.Matches(sentence).Any(match => valid.Contains(match.Groups[1].Value)))
            .ToArray();
        return new CitationResult(factual.Count > 0 && uncited.Length == 0, factual.Count, uncited);
    }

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
