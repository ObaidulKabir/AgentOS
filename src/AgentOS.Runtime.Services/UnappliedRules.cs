using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Semantics;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Reports what a module declares and a run does not apply, so an author is never led to think a rule is in force
/// when it is not. Rules that reach <see cref="Deployment"/>'s own checks are reported there; this covers the ones
/// that never do.
/// </summary>
internal static class UnappliedRules
{
    /// <summary>The one preference model selection already meets, because it takes the lowest listed price.</summary>
    private const string MetPreference = "lowerCost";

    public static void OfAgent(CompiledModule compiled, AgentDefinitionCsm agent, List<string> warnings)
    {
        LostInTheMerge(compiled, agent, warnings);
        foreach (var profile in agent.Profiles)
        {
            foreach (var rule in profile.Autonomy)
            {
                warnings.Add($"rule '{Spoken(rule)}' of profile '{profile.Name}' of agent '{agent.Name}' is not enforced yet: switching to a profile changes only the model, so the agent keeps its own rules");
            }
        }

        Preferences($"agent '{agent.Name}'", agent.ModelRequirements, warnings);
        foreach (var profile in agent.Profiles)
        {
            Preferences($"profile '{profile.Name}' of agent '{agent.Name}'", profile.ModelRequirements, warnings);
        }
    }

    public static void OfApplication(CompiledModule compiled, ApplicationVersionCsm application, List<string> warnings)
    {
        foreach (var other in compiled.Nodes.OfType<ApplicationVersionCsm>().Where(other => other.Id != application.Id))
        {
            warnings.Add($"application '{other.Name}' is not run: only the first application of a module is, '{application.Name}'");
        }

        var running = application.Objectives.First(objective => objective.Kind == "Achievement");
        foreach (var objective in application.Objectives.Where(objective => objective != running))
        {
            warnings.Add($"objective '{objective.Name}' is not run: only the first achievement objective of an application is, '{running.Name}'");
        }

        var textInputs = DeclaredWork.TextInputs(application);
        var defaultOnly = application.Inputs.Select(input => input.Name).Except(textInputs).ToHashSet(StringComparer.Ordinal);
        foreach (var item in running.WorkItems)
        {
            foreach (var name in item.ArgumentSources.SelectMany(WorkInputs.NamesIn).Distinct().Where(name => defaultOnly.Contains(name) && !item.DependsOn.Contains(name)))
            {
                warnings.Add($"input '{name}' of work item '{item.Name}' is not given to its agent: a run carries one input text{(textInputs.Count == 0 ? "" : $", for '{string.Join("' and '", textInputs)}'")}, and does not use the default of '{name}'");
            }

            foreach (var dependency in item.SoftDependsOn)
            {
                warnings.Add($"'after {dependency} soft' of work item '{item.Name}' is treated as 'after {dependency}': the item always waits for '{dependency}'");
            }
        }

        foreach (var source in application.Requires.Where(requires => requires.Kind == "Source"))
        {
            warnings.Add($"source '{source.Name}' that application '{application.Name}' requires is not connected yet, so no agent is given it");
        }

        foreach (var limit in application.BudgetLimits.Where(limit => !limit.IsUpperBound))
        {
            warnings.Add($"budget limit '{limit.Dimension} >= {limit.LimitSource}' is not enforced: only an upper limit, written '<=', is");
        }

        foreach (var evaluator in compiled.Nodes.OfType<EvaluatorCsm>())
        {
            Preferences($"evaluator '{evaluator.Name}'", evaluator.ModelRequirements, warnings);
        }
    }

    /// <summary>
    /// An agent keeps one rule for each action (<see cref="AutonomyMerge"/>). A stricter rule for the whole action replacing a looser one is what
    /// the language promises and is not reported. Losing a rule to one that covers something else is: 'allow message A' beside
    /// 'allow message B', or 'allow tools' beside 'deny tools with effects write.*'. A trait's own rules are not in the compiled
    /// module, so only the agent's and its base agent's are compared.
    /// </summary>
    private static void LostInTheMerge(CompiledModule compiled, AgentDefinitionCsm agent, List<string> warnings)
    {
        var kept = agent.EffectiveAutonomy.ToDictionary(Key, StringComparer.Ordinal);
        var inherited = agent.ExtendsAgentId is { } id ? (compiled.FindById(id) as AgentDefinitionCsm)?.Autonomy ?? [] : [];
        foreach (var rule in agent.Autonomy.Concat(inherited).Distinct())
        {
            if (kept.TryGetValue(Key(rule), out var winner) && winner != rule && IsLoss(rule, winner))
            {
                warnings.Add($"autonomy rule '{Spoken(rule)}' of agent '{agent.Name}' is not installed: an agent keeps one rule for '{Key(rule)}', and that is '{Spoken(winner)}'");
            }
        }
    }

    private static bool IsLoss(CsmAutonomyRule rule, CsmAutonomyRule winner)
    {
        // Two depths merge to the smaller one, and two deadlines for one role to the earlier one. Both rules are honoured.
        if (rule.Verdict == winner.Verdict)
        {
            return !(Key(rule) is "split" or "delegate") && !AskSameRole(rule, winner);
        }

        // The winner is stricter. It covers the losing rule when it governs the whole action, and not when it names a part of it.
        return Scope(winner).Contains(' ', StringComparison.Ordinal) && Key(winner) == Words(winner)[0] && Scope(rule) != Scope(winner);
    }

    /// <summary>What a rule governs: its action, without the role and the deadline an approval names.</summary>
    private static string Scope(CsmAutonomyRule rule) =>
        rule.Verdict == nameof(AutonomyVerdict.RequireApproval) && Checker.TryReadApprovalRule(rule.Action, out var action, out _, out _)
            ? action
            : rule.Action;

    private static bool AskSameRole(CsmAutonomyRule rule, CsmAutonomyRule winner) =>
        Checker.TryReadAskRule(Words(rule), out var role, out _) && Checker.TryReadAskRule(Words(winner), out var other, out _) && role == other;

    private static void Preferences(string owner, IReadOnlyList<CsmModelRequirement> requirements, List<string> warnings)
    {
        foreach (var need in ModelNeeds.Needs(requirements).Where(need => !need.Required && !(need.Name == MetPreference && need.Comparison is null)))
        {
            warnings.Add($"'prefer {need.Name}{(need.Comparison is null ? "" : " " + need.Comparison)}' of {owner} is not used yet: model selection takes the lowest listed price of the models that meet every 'require'");
        }
    }

    private static string Key(CsmAutonomyRule rule) => AutonomyMerge.ActionKey(Enum.Parse<AutonomyVerdict>(rule.Verdict), rule.Action);

    private static string[] Words(CsmAutonomyRule rule) => rule.Action.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string Spoken(CsmAutonomyRule rule) =>
        $"{(rule.Verdict == nameof(AutonomyVerdict.RequireApproval) ? "require approval" : rule.Verdict.ToLowerInvariant())} {rule.Action}{(rule.WhereSource is null ? "" : " where " + rule.WhereSource)}";
}
