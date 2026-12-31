using System.Globalization;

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
    /// must not merge or one would silently replace the other. <c>run</c>, <c>read</c> and <c>write</c> also keep the
    /// name, because admission combines a bare rule with a named one (ADR-0058). <c>message</c> must not: a
    /// <c>deny message</c> has to stop a later <c>allow message Researcher</c> (ADR-0037).</summary>
    public static string ActionKey(AutonomyRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return ActionKey(rule.Verdict, rule.Action);
    }

    /// <summary>The same key for a rule read from a compiled module.</summary>
    public static string ActionKey(AutonomyVerdict verdict, string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var words = action.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return "";
        }

        var index = verdict == AutonomyVerdict.RequireApproval && words[0] == "for" ? 1 : 0;
        if (index >= words.Length)
        {
            return "";
        }

        var verb = words[index];
        return index + 1 < words.Length && verb is "call" or "run" or "read" or "write"
            ? $"{verb} {words[index + 1]}"
            : verb;
    }

    /// <summary>Whether a rule denies tools, or asks approval for them: <c>tools …</c> or <c>call X …</c>. A bare <c>call</c> is a model call.</summary>
    public static bool LimitsTools(AutonomyRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return LimitsTools(rule.Verdict, rule.Action);
    }

    /// <summary>The same for a rule read from a compiled module.</summary>
    public static bool LimitsTools(AutonomyVerdict verdict, string action)
    {
        if (verdict == AutonomyVerdict.Allow
            || (verdict == AutonomyVerdict.RequireApproval && !Semantics.Checker.TryReadApprovalRule(action, out action, out _, out _)))
        {
            return false;
        }

        var words = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words is ["tools", ..] or ["call", _, ..];
    }

    /// <summary>
    /// The depth of a <c>split depth &lt;= N</c> or <c>delegate depth &lt;= N</c> rule, or null for any other rule. Two allows of one
    /// such action merge to the smaller depth, and a larger one counts as widening (ADR-0005, ADR-0043, ADR-0051).
    /// A rule without a depth never compares with one.
    /// </summary>
    private static int? DepthBound(AutonomyRule rule)
    {
        var words = rule.Action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words is [var verb, "depth", "<=", var limit] && verb is "split" or "delegate"
            && int.TryParse(limit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var depth)
            ? depth
            : null;
    }

    /// <summary>Reads an unconditional 'spend &lt;= N USD per assignment' action. Null is unreadable, not unlimited.</summary>
    public static decimal? AssignmentSpendLimit(string action, bool conditional)
    {
        var words = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return !conditional && words is ["spend", "<=", var amount, "USD", "per", "assignment"]
            && decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var limit) && limit >= 0
            ? limit
            : null;
    }

    private static bool NarrowerAssignmentSpend(string key, AutonomyRule rule, AutonomyRule other) =>
        key == "spend"
        && AssignmentSpendLimit(other.Action, other.Where is not null) is { } current
        && (AssignmentSpendLimit(rule.Action, rule.Where is not null) is not { } parsed || parsed < current);

    private static bool EarlierQuestionDeadline(AutonomyRule rule, AutonomyRule other, bool preferExplicit = false) =>
        Semantics.Checker.TryReadAskRule(rule.Action.Split(' ', StringSplitOptions.RemoveEmptyEntries), out var role, out var deadline)
        && deadline is { } earlier
        && Semantics.Checker.TryReadAskRule(other.Action.Split(' ', StringSplitOptions.RemoveEmptyEntries), out var otherRole, out var otherDeadline)
        && role == otherRole
        && (otherDeadline is { } later ? earlier < later : preferExplicit);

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
                        && ((DepthBound(rule) is { } narrower && DepthBound(existing) is { } current && narrower < current)
                            || NarrowerAssignmentSpend(key, rule, existing)
                            || EarlierQuestionDeadline(rule, existing, preferExplicit: true))))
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
                        && ((DepthBound(rule) is { } wider && DepthBound(baseRule) is { } allowed && wider > allowed)
                            || NarrowerAssignmentSpend(key, baseRule, rule)
                            || EarlierQuestionDeadline(baseRule, rule)))))
                yield return (key, baseRule, rule);
        }
    }
}
