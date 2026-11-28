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
    /// (<c>allow spend &lt;= 2 USD ...</c> -&gt; <c>spend</c>).</summary>
    public static string ActionKey(AutonomyRule rule) => rule.Action.Split(' ', 2)[0];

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
                if (!byKey.TryGetValue(key, out var existing) || Restrictiveness(rule.Verdict) > Restrictiveness(existing.Verdict))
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
            if (baselineByKey.TryGetValue(key, out var baseRule) && Restrictiveness(rule.Verdict) < Restrictiveness(baseRule.Verdict))
                yield return (key, baseRule, rule);
        }
    }
}
