namespace AgentOS.Language.Ast;

/// <summary>
/// Shared autonomy-rule composition used by both <see cref="Semantics.Checker"/> (to validate
/// ADR-0005: "profiles and traits never widen autonomy") and <see cref="Csm.Lowering"/> (to
/// record an agent's effective, merged autonomy in the CSM) - defined once so the rule they
/// enforce and the rule the CSM reports can never drift apart.
/// </summary>
public static class AutonomyMerge
{
    /// <summary>The action an autonomy rule governs, used to match rules about "the same thing"
    /// across an agent, its traits and its base - the first word of the free-text action
    /// (<c>allow spend &lt;= 2 USD ...</c> -&gt; <c>spend</c>). A bare <c>call</c> is a model call,
    /// while <c>call WebSearch</c> invokes that capability: different actions (ADR-0037), so they
    /// must not merge or one would silently replace the other.</summary>
    public static string ActionKey(AutonomyRule rule)
    {
        var words = rule.Action.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return "";
        }

        return words.Length > 1 && words[0] == "call" ? $"call {words[1]}" : words[0];
    }

    /// <summary>
    /// The depth of a <c>split depth &lt;= N</c> rule, or null for any other rule. Two split allows merge to the smaller depth,
    /// and a larger one counts as widening (ADR-0005, ADR-0043). A rule without a depth never compares with one.
    /// </summary>
    private static int? SplitDepth(AutonomyRule rule)
    {
        var words = rule.Action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words is ["split", "depth", "<=", var limit]
            && int.TryParse(limit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var depth)
            ? depth
            : null;
    }

    private static int Restrictiveness(AutonomyVerdict v) => v switch
    {
        AutonomyVerdict.Deny => 2,
        AutonomyVerdict.RequireApproval => 1,
        _ => 0,
    };

    /// <summary>Merges autonomy rules from multiple sources, keeping the most restrictive verdict per action key (ADR-0005).</summary>
    public static List<AutonomyRule> MergeMostRestrictive(IEnumerable<IReadOnlyList<AutonomyRule>> sources)
    {
        var byKey = new Dictionary<string, AutonomyRule>();
        foreach (var rules in sources)
            foreach (var rule in rules)
            {
                var key = ActionKey(rule);
                if (!byKey.TryGetValue(key, out var existing)
                    || Restrictiveness(rule.Verdict) > Restrictiveness(existing.Verdict)
                    || (Restrictiveness(rule.Verdict) == Restrictiveness(existing.Verdict)
                        && SplitDepth(rule) is { } narrower && SplitDepth(existing) is { } current && narrower < current))
                    byKey[key] = rule;
            }
        return [.. byKey.Values];
    }

    /// <summary>Rules in <paramref name="candidate"/> that would relax (widen) a verdict <paramref name="baseline"/> already set for the same action key.</summary>
    public static IEnumerable<(string ActionKey, AutonomyRule BaselineRule, AutonomyRule WideningRule)> FindWideningRules(
        IReadOnlyList<AutonomyRule> baseline, IReadOnlyList<AutonomyRule> candidate)
    {
        var baselineByKey = baseline.ToDictionary(ActionKey, r => r);
        foreach (var rule in candidate)
        {
            var key = ActionKey(rule);
            if (baselineByKey.TryGetValue(key, out var baseRule)
                && (Restrictiveness(rule.Verdict) < Restrictiveness(baseRule.Verdict)
                    || (Restrictiveness(rule.Verdict) == Restrictiveness(baseRule.Verdict)
                        && SplitDepth(rule) is { } wider && SplitDepth(baseRule) is { } allowed && wider > allowed)))
                yield return (key, baseRule, rule);
        }
    }
}
