using System.Globalization;
using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;

namespace AgentOS.Language.Semantics;

/// <summary>
/// Semantic checks over a parsed <see cref="ModuleFile"/> (AOL §11). Scope of this first pass:
/// type resolution for fields/parameters/return types; capability conformance for
/// <c>provides</c>/work-item calls; and the single check that matters architecturally more than
/// any other at this stage — that a <c>work</c> item's inferred and explicit dependencies form a
/// DAG (AOL-10, Domain Model §5.4, checked statically per AOL-11 "Hard work dependencies form a
/// DAG"). Agent-name resolution for <c>uses</c>/assignees is advisory (warnings), since roles and
/// cross-module imports are not resolved yet — see <see cref="Binder.IsKnownOrImported"/>.
/// </summary>
public sealed class Checker
{
    private readonly ModuleFile _module;
    private readonly DiagnosticBag _diagnostics;
    public Binder Binder { get; }

    public Checker(ModuleFile module, DiagnosticBag diagnostics)
    {
        _module = module;
        _diagnostics = diagnostics;
        Binder = new Binder(module, diagnostics);
    }

    public void Check()
    {
        foreach (var decl in _module.Declarations)
        {
            switch (decl)
            {
                case TypeDecl t: CheckTypeDecl(t); break;
                case ArtifactDecl a: CheckFields(a.Fields); break;
                case CapabilityDecl c: CheckCapability(c); break;
                case AgentDecl a: CheckAgent(a); break;
                case ContractDecl c: CheckContract(c); break;
                case EvaluatorDecl e: CheckEvaluator(e); break;
                case TraitDecl t: CheckAskRules($"trait '{t.Name}'", t.Autonomy); break;
                case UnionDecl u: CheckUnion(u); break;
                case TestDecl t: CheckTestDecl(t); break;
                case ApplicationDecl a: CheckApplication(a); break;
            }
        }
        CheckAllMatchExpressions();
        CheckRemediationWaiverRoles();
    }

    private void CheckUnion(UnionDecl u)
    {
        foreach (var c in u.Cases)
            CheckFields(c.Fields);
    }

    /// <summary>
    /// Finds every <c>match</c> expression reachable from a declaration and checks it for
    /// exhaustiveness (AOL §5.4). This does not have full type inference, so it identifies the
    /// matched union by the arm case names themselves, not by the subject's declared type:
    /// every case name must belong to some declared union, all the names used must come from
    /// the SAME union, and that union's full case list must be covered. Known gap: not every
    /// expression-bearing position in the grammar is scanned (see <see cref="CollectCheckedExpressions"/>'s own comment).
    /// </summary>
    private void CheckAllMatchExpressions()
    {
        var unions = Binder.Declarations.Values.OfType<UnionDecl>().ToList();
        if (unions.Count == 0) return; // nothing a match could exhaustively cover anyway

        foreach (var expr in CollectCheckedExpressions())
            foreach (var match in ExprWalker.CollectMatchExpressions(expr))
                CheckMatchExhaustiveness(match, unions);
    }

    private void CheckMatchExhaustiveness(MatchExpr match, List<UnionDecl> unions)
    {
        var armCaseNames = match.Arms.Select(a => a.CaseName).ToList();
        var owners = new Dictionary<string, UnionDecl>();
        bool anyUnknown = false;
        foreach (var name in armCaseNames)
        {
            var owner = unions.FirstOrDefault(u => u.Cases.Any(c => c.Name == name));
            if (owner is null)
            {
                _diagnostics.ReportError("AOL3028", $"'{name}' is not a case of any declared union", match.Span);
                anyUnknown = true;
            }
            else owners[name] = owner;
        }
        if (anyUnknown) return;

        var distinctOwners = owners.Values.Distinct().ToList();
        if (distinctOwners.Count > 1)
        {
            _diagnostics.ReportError("AOL3029",
                $"Match arms reference cases from more than one declared union ({string.Join(", ", distinctOwners.Select(o => o.Name))})", match.Span);
            return;
        }

        var union = distinctOwners[0];
        var missing = union.Cases.Select(c => c.Name).Where(name => !armCaseNames.Contains(name)).ToList();
        if (missing.Count > 0)
            _diagnostics.ReportError("AOL3030",
                $"Match on union '{union.Name}' is not exhaustive; missing case(s): {string.Join(", ", missing)}", match.Span);
    }

    /// <summary>
    /// Every expression position this checker already knows the shape of, gathered once so
    /// match-exhaustiveness checking (and anything else that needs "every expression in the
    /// module") has one place to look. Not fully exhaustive itself: deeply nested positions this
    /// parser doesn't yet have dedicated AST for (e.g. inside a capability's quality/cost
    /// sections) obviously aren't covered, and aren't claimed to be.
    /// </summary>
    private IEnumerable<Expr> CollectCheckedExpressions()
    {
        foreach (var decl in _module.Declarations)
        {
            switch (decl)
            {
                case TypeDecl t:
                    if (t.AliasOf?.Refinement is { } aliasRef) yield return aliasRef;
                    foreach (var e in FieldExpressions(t.Fields)) yield return e;
                    break;
                case ArtifactDecl a:
                    foreach (var e in FieldExpressions(a.Fields)) yield return e;
                    break;
                case UnionDecl u:
                    foreach (var c in u.Cases)
                        foreach (var e in FieldExpressions(c.Fields)) yield return e;
                    break;
                case CapabilityDecl c:
                    foreach (var p in c.Parameters) if (p.DefaultValue is { } d) yield return d;
                    break;
                case EvaluatorDecl ev:
                    if (ev.Rubric is { } rubric) yield return rubric;
                    foreach (var p in ev.Parameters) if (p.DefaultValue is { } d) yield return d;
                    foreach (var e in ModelExpressions(ev.Model)) yield return e;
                    break;
                case AgentDecl ag:
                    if (ag.Role is { } role) yield return role;
                    foreach (var e in ModelExpressions(ag.Model)) yield return e;
                    foreach (var e in AutonomyExpressions(ag.Autonomy)) yield return e;
                    foreach (var pr in ag.Profiles)
                    {
                        foreach (var e in ModelExpressions(pr.Model)) yield return e;
                        foreach (var e in AutonomyExpressions(pr.Autonomy)) yield return e;
                    }
                    break;
                case ContractDecl ct:
                    foreach (var cr in ct.Criteria) yield return cr.Check;
                    break;
                case TestDecl td:
                    foreach (var g in td.Givens) yield return g.Value;
                    foreach (var e in td.Expects) yield return e.Condition;
                    break;
                case ApplicationDecl app:
                    foreach (var i in app.Inputs) if (i.DefaultValue is { } di) yield return di;
                    foreach (var o in app.Outputs) yield return o.ValueRef;
                    foreach (var cfg in app.Configs) if (cfg.DefaultValue is { } dc) yield return dc;
                    if (app.Budget is { } budget)
                    {
                        foreach (var l in budget.Limits) yield return l.Limit;
                        if (budget.WarnAt is { } warn) yield return warn;
                    }
                    foreach (var objective in app.Objectives)
                    {
                        foreach (var w in objective.WorkItems)
                        {
                            foreach (var arg in w.Arguments) yield return arg;
                            if (w.AcceptContract is { } acc) yield return acc;
                        }
                        if (objective.Outcome is { } outcome) yield return outcome.Value;
                    }
                    foreach (var r in app.Reactions) if (r.Where is { } rw) yield return rw;
                    foreach (var p in app.Policies) foreach (var e in AutonomyExpressions(p.Rules)) yield return e;
                    break;
            }
        }
    }

    private static IEnumerable<Expr> FieldExpressions(IReadOnlyList<FieldDecl> fields)
    {
        foreach (var f in fields)
        {
            if (f.Type.Refinement is { } r) yield return r;
            if (f.DefaultValue is { } d) yield return d;
        }
    }

    private static IEnumerable<Expr> ModelExpressions(ModelBinding? model) =>
        model?.Requirements.Where(r => r.Value is not null).Select(r => r.Value!) ?? [];

    private static IEnumerable<Expr> AutonomyExpressions(IReadOnlyList<AutonomyRule> rules) =>
        rules.Where(r => r.Where is not null).Select(r => r.Where!);

    private void CheckTypeDecl(TypeDecl t)
    {
        if (t.AliasOf is { } alias) Binder.Resolve(alias);
        CheckFields(t.Fields);
    }

    private void CheckFields(IReadOnlyList<FieldDecl> fields)
    {
        foreach (var f in fields) Binder.Resolve(f.Type);
    }

    private void CheckCapability(CapabilityDecl c)
    {
        foreach (var p in c.Parameters) Binder.Resolve(p.Type);
        Binder.Resolve(c.ReturnType);
    }

    private void CheckContract(ContractDecl c)
    {
        foreach (var p in c.Parameters) Binder.Resolve(p.Type);
        Binder.Resolve(c.SubjectType);

        foreach (var criterion in c.Criteria)
            foreach (var (name, call) in ExprWalker.CollectPlainCalls(criterion.Check))
                CheckCriterionCall(c, name, call, criterion);
    }

    /// <summary>
    /// Only resolves declared given-types here; a given's value and every expect are not
    /// evaluated at check time (checking must stay bounded-cost and IO-free — AOL §6.1,
    /// ADR-0004 — but <c>fixture(...)</c> reads a file and belongs to the test runner, not here).
    /// </summary>
    private void CheckTestDecl(TestDecl t)
    {
        foreach (var given in t.Givens)
            if (given.Type is not null) Binder.Resolve(given.Type);
    }

    private void CheckEvaluator(EvaluatorDecl e)
    {
        foreach (var p in e.Parameters) Binder.Resolve(p.Type);
        Binder.Resolve(e.ReturnType);
        if (e.Kind == EvaluatorKind.Model && e.Rubric is null)
            _diagnostics.ReportError("AOL3015", $"Model evaluator '{e.Name}' needs a 'rubric = ...' in its judged-by-model block", e.Span);
    }

    /// <summary>
    /// A contract criterion's calls must be declared evaluators (AOL §11.3 "every mandatory
    /// criterion has an evaluator for the right subject type"): right argument count, and when the
    /// first argument is <c>subject</c>, the evaluator's first parameter must be the contract's subject type.
    /// Built-in expression functions are fine; unknown names are warnings (they may be imported).
    /// </summary>
    private void CheckCriterionCall(ContractDecl contract, string name, CallExpr call, CriterionDecl criterion)
    {
        var evaluator = Binder.FindEvaluator(name);
        if (evaluator is null)
        {
            if (!Evaluation.Functions.IsBuiltIn(name) && !Binder.IsKnownOrImported(name))
                _diagnostics.ReportWarning("AOL3013",
                    $"Contract '{contract.Name}' calls '{name}', which is not a declared or imported evaluator", criterion.Span);
            return;
        }

        if (call.Arguments.Count != evaluator.Parameters.Count)
            _diagnostics.ReportError("AOL3016",
                $"Evaluator '{evaluator.Name}' takes {evaluator.Parameters.Count} argument(s), found {call.Arguments.Count}", criterion.Span);

        if (call.Arguments.Count > 0 && call.Arguments[0] is IdentifierExpr { Name: "subject" }
            && evaluator.Parameters.Count > 0 && evaluator.Parameters[0].Type.Name != contract.SubjectType.Name)
            _diagnostics.ReportError("AOL3014",
                $"Evaluator '{evaluator.Name}' judges '{evaluator.Parameters[0].Type.Name}', but contract '{contract.Name}' is for '{contract.SubjectType.Name}'", criterion.Span);
    }

    /// <summary>
    /// AOL §5.6: a contract <c>for T</c> can only gate work whose capability returns <c>T</c>;
    /// the accept expression must be a call to a declared contract with the right argument count.
    /// </summary>
    private void CheckAccept(WorkDecl work)
    {
        if (work.AcceptContract is not CallExpr { Callee: IdentifierExpr callee } call)
        {
            _diagnostics.ReportError("AOL3010", $"Work item '{work.Name}': 'accept' needs a contract call such as accept MyContract(args)", work.Span);
            return;
        }

        var contract = Binder.FindContract(callee.Name);
        if (contract is null)
        {
            if (!Binder.IsKnownOrImported(callee.Name))
                _diagnostics.ReportError("AOL3010", $"Work item '{work.Name}' accepts '{callee.Name}', which is not a contract declared in this module", work.Span);
            return;
        }

        if (call.Arguments.Count != contract.Parameters.Count)
            _diagnostics.ReportError("AOL3012",
                $"Contract '{contract.Name}' takes {contract.Parameters.Count} argument(s), found {call.Arguments.Count}", work.Span);

        var capability = Binder.FindCapability(work.CapabilityName);
        if (capability is not null && capability.ReturnType.Name != contract.SubjectType.Name)
            _diagnostics.ReportError("AOL3011",
                $"Contract '{contract.Name}' is for '{contract.SubjectType.Name}', but work item '{work.Name}' produces '{capability.ReturnType.Name}'", work.Span);
    }

    private void CheckAgent(AgentDecl agent)
    {
        foreach (var provided in agent.Provides)
        {
            if (Binder.FindCapability(provided) is null)
                _diagnostics.ReportError("AOL3004",
                    $"Agent '{agent.Name}' provides '{provided}', which is not a capability declared in this module", agent.Span);
        }

        foreach (var used in agent.Uses)
        {
            if (!Binder.IsKnownOrImported(used))
                _diagnostics.ReportWarning("AOL3006",
                    $"Agent '{agent.Name}' uses '{used}', which is neither declared nor imported in this module " +
                    "(cross-module capability resolution is not implemented yet)", agent.Span);
        }

        CheckAskRules($"agent '{agent.Name}'", agent.Autonomy);
        foreach (var profile in agent.Profiles)
            CheckAskRules($"profile '{profile.Name}' of agent '{agent.Name}'", profile.Autonomy);

        var seenProfiles = new HashSet<string>();
        foreach (var profile in agent.Profiles)
            if (!seenProfiles.Add(profile.Name))
                _diagnostics.ReportError("AOL3025", $"Agent '{agent.Name}' declares profile '{profile.Name}' more than once", profile.Span);

        var traits = new List<TraitDecl>();
        foreach (var traitName in agent.Traits)
        {
            var trait = Binder.FindTrait(traitName);
            if (trait is null)
                _diagnostics.ReportError("AOL3026", $"Agent '{agent.Name}' composes with trait '{traitName}', which is not declared in this module", agent.Span);
            else
                traits.Add(trait);
        }

        AgentDecl? baseAgentDecl = null;
        if (agent.ExtendsAgent is { } baseName)
        {
            baseAgentDecl = Binder.FindAgent(baseName);
            if (baseAgentDecl is null)
                _diagnostics.ReportError("AOL3007", $"Agent '{agent.Name}' extends undeclared agent '{baseName}'", agent.Span);
        }

        var effective = AutonomyMerge.MergeMostRestrictive(
            [agent.Autonomy, .. traits.Select(t => t.Autonomy), baseAgentDecl?.Autonomy ?? []]);

        foreach (var profile in agent.Profiles)
            foreach (var (key, baseRule, wideningRule) in AutonomyMerge.FindWideningRules(effective, profile.Autonomy))
                _diagnostics.ReportError("AOL3027",
                    $"Profile '{profile.Name}' on agent '{agent.Name}' would widen action '{key}' from '{baseRule.Verdict}' to '{wideningRule.Verdict}' (ADR-0005: profiles never widen autonomy)",
                    wideningRule.Span);
    }

    /// <summary>
    /// An agent asks a person only when its rule names who may answer: <c>allow ask by role &lt;role&gt;</c> (ADR-0056, decision 8 and
    /// question 4). An allow without a role would ask no one, so it is refused. Deny and require approval need no role.
    /// </summary>
    private void CheckAskRules(string owner, IReadOnlyList<AutonomyRule> rules)
    {
        foreach (var rule in rules)
        {
            var words = rule.Action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (rule.Verdict == AutonomyVerdict.RequireApproval)
            {
                if (!TryReadApprovalRule(rule.Action, out var action, out _, out _))
                    _diagnostics.ReportError("AOL3033", $"The rule 'require approval {rule.Action}' of {owner} needs an action and, if specified, a positive deadline such as 'within 30m'", rule.Span);
                else if (words is ["ask", ..] && action != "ask")
                    _diagnostics.ReportError("AOL3032", $"The rule 'require approval {rule.Action}' of {owner} has an unsupported ask qualifier", rule.Span);
                continue;
            }

            if (words.Length == 0 || words[0] != "ask")
                continue;

            var spoken = rule.Verdict switch
            {
                AutonomyVerdict.Deny => "deny",
                _ => "allow",
            };
            if (words is ["ask"] && rule.Verdict != AutonomyVerdict.Allow)
                continue;

            if (!TryReadAskRule(words, out _, out _))
                _diagnostics.ReportError("AOL3032",
                    $"The rule '{spoken} {rule.Action}' of {owner} must name who answers, written '{spoken} ask by role <role>' with an optional positive 'within 30m'", rule.Span);
        }
    }

    /// <summary>Reads an ask role and optional deadline from parser-normalized or packaged rule text.</summary>
    public static bool TryReadAskRule(string[] words, out string? role, out TimeSpan? timeout)
    {
        role = null;
        timeout = null;
        if (words is ["ask", "by", "role", var bareRole])
        {
            role = bareRole;
            return true;
        }

        if (words is not ["ask", "by", "role", _, "within", _, ..] || words.Length is not (6 or 7))
            return false;

        if (!TryReadRuleDuration(words.AsSpan(5), out var duration))
            return false;
        role = words[3];
        timeout = duration;
        return true;
    }

    /// <summary>Separates optional approval role and deadline from the action's own qualifiers.</summary>
    public static bool TryReadApprovalRule(string source, out string action, out string? role, out TimeSpan? timeout)
    {
        var words = source.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        role = null;
        timeout = null;
        var end = words.Length;
        var within = Array.IndexOf(words, "within");
        if (within >= 0)
        {
            end = within;
            if (!TryReadRuleDuration(words.AsSpan(within + 1), out var duration))
            {
                action = "";
                return false;
            }
            timeout = duration;
        }

        if (end >= 4 && words[end - 3] == "by" && words[end - 2] == "role")
        {
            role = words[end - 1];
            end -= 3;
        }
        action = string.Join(' ', words, 0, end);
        return end > 0;
    }

    private static bool TryReadRuleDuration(ReadOnlySpan<string> words, out TimeSpan duration)
    {
        duration = default;
        if (words.Length is not (1 or 2))
            return false;

        // The lexer keeps the original text of "30m", but separates some units ("30 h") into two tokens.
        var amountText = words[0].AsSpan();
        var unitAt = amountText.IndexOfAnyExceptInRange('0', '9');
        if (words.Length == 1 && unitAt <= 0)
            return false;

        var unit = words.Length == 2 ? words[1].AsSpan() : amountText[unitAt..];
        if (words.Length == 1)
            amountText = amountText[..unitAt];
        if (!long.TryParse(amountText, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            return false;

        var ticksPerUnit = unit switch
        {
            "ms" => TimeSpan.TicksPerMillisecond,
            "s" => TimeSpan.TicksPerSecond,
            "m" => TimeSpan.TicksPerMinute,
            "h" => TimeSpan.TicksPerHour,
            "d" => TimeSpan.TicksPerDay,
            _ => 0L,
        };
        if (ticksPerUnit == 0 || amount > long.MaxValue / ticksPerUnit)
            return false;

        duration = TimeSpan.FromTicks(amount * ticksPerUnit);
        return true;
    }

    private static readonly HashSet<string> KnownEventFamilies =
    [
        "Application", "Deployment", "Execution", "Objective", "WorkItem", "WorkAssigned", "Agent", "AgentInstance",
        "Space", "Member", "Interaction", "Delegation", "Artifact", "Memory", "Context", "Budget", "Allocation",
        "QualityGate", "Evaluation", "Approval", "Permission", "CommandRejected", "Resource", "Timer", "Remediation", "Audit",
    ];

    private void CheckApplication(ApplicationDecl app)
    {
        foreach (var policy in app.Policies)
            CheckAskRules($"policy '{policy.Name}'", policy.Rules.Where(rule => rule.Verdict == AutonomyVerdict.RequireApproval).ToArray());

        foreach (var r in app.Requires)
            if (r.Type is not null) Binder.Resolve(r.Type);

        foreach (var objective in app.Objectives)
            CheckObjective(objective);
        foreach (var reaction in app.Reactions)
            CheckReaction(app, reaction);
    }

    /// <summary>
    /// Cross-checks a contract's <c>request waiver from &lt;role&gt;</c> remediation step (AOL
    /// §Appendix A) against roles actually declared via <c>requires role</c> (AOL §4.7).
    /// Contracts are standalone module-level declarations any application can use, so this looks
    /// across every application's declared roles, not just one. If the module declares no roles
    /// at all, this is skipped — the feature is unused, not violated.
    /// </summary>
    private void CheckRemediationWaiverRoles()
    {
        var declaredRoles = _module.Declarations.OfType<ApplicationDecl>()
            .SelectMany(a => a.Requires)
            .Where(r => r.Kind == RequiresKind.Role)
            .Select(r => r.Name)
            .ToHashSet();
        if (declaredRoles.Count == 0) return;

        foreach (var contract in _module.Declarations.OfType<ContractDecl>())
            foreach (var step in contract.Remediation)
                if (step.Kind == "request waiver" && step.Role is { } role && !declaredRoles.Contains(role))
                    _diagnostics.ReportWarning("AOL3031",
                        $"Contract '{contract.Name}' requests a waiver from role '{role}', which no application declares via 'requires role'", step.Span);
    }

    /// <summary>Reaction commands must refer to things that exist (AOL §8.2): agents, their profiles, objectives, work items.</summary>
    private void CheckReaction(ApplicationDecl app, ReactionDecl reaction)
    {
        string family = reaction.EventType.Split('.')[0];
        if (!KnownEventFamilies.Contains(family))
            _diagnostics.ReportWarning("AOL3022", $"Reaction listens for '{reaction.EventType}', which is not in the standard event catalog", reaction.Span);

        var workNames = app.Objectives.SelectMany(o => o.WorkItems).Select(w => w.Name).ToHashSet();
        var objectiveNames = app.Objectives.Select(o => o.Name).ToHashSet();

        foreach (var cmd in reaction.Commands)
        {
            switch (cmd.Kind)
            {
                case "switch":
                {
                    var agent = Binder.FindAgent(cmd.Args[0]);
                    if (agent is null)
                        _diagnostics.ReportError("AOL3020", $"'switch' names agent '{cmd.Args[0]}', which is not declared in this module", cmd.Span);
                    else if (!agent.Profiles.Any(p => p.Name == cmd.Args[1]))
                        _diagnostics.ReportError("AOL3021", $"Agent '{agent.Name}' has no profile '{cmd.Args[1]}'", cmd.Span);
                    break;
                }
                case "activate" when !objectiveNames.Contains(cmd.Args[0]):
                    _diagnostics.ReportError("AOL3023", $"'activate' names objective '{cmd.Args[0]}', which is not in application '{app.Name}'", cmd.Span);
                    break;
                case "assign":
                    if (!workNames.Contains(cmd.Args[0]))
                        _diagnostics.ReportError("AOL3024", $"'assign' names work item '{cmd.Args[0]}', which is not in application '{app.Name}'", cmd.Span);
                    if (Binder.FindAgent(cmd.Args[1]) is null)
                        _diagnostics.ReportError("AOL3020", $"'assign' names agent '{cmd.Args[1]}', which is not declared in this module", cmd.Span);
                    break;
                case "request revision" when !workNames.Contains(cmd.Args[0]):
                    _diagnostics.ReportError("AOL3024", $"'request revision' names work item '{cmd.Args[0]}', which is not in application '{app.Name}'", cmd.Span);
                    break;
            }
        }
    }

    private void CheckObjective(ObjectiveDecl objective)
    {
        var workByName = objective.WorkItems.ToDictionary(w => w.Name);

        foreach (var work in objective.WorkItems)
        {
            if (Binder.FindCapability(work.CapabilityName) is null)
                _diagnostics.ReportError("AOL3003",
                    $"Work item '{work.Name}' calls '{work.CapabilityName}', which is not a capability declared in this module", work.Span);

            if (Binder.FindAgent(work.Assignee) is null && work.Assignee != "any")
                _diagnostics.ReportWarning("AOL3008",
                    $"Work item '{work.Name}' is assigned to '{work.Assignee}', which is not a declared agent " +
                    "(it may be a role name, which is not resolved yet)", work.Span);

            if (work.AcceptContract is not null) CheckAccept(work);

            foreach (var afterDep in work.AfterDependencies)
                if (!workByName.ContainsKey(afterDep.Name))
                    _diagnostics.ReportError("AOL3009",
                        $"Work item '{work.Name}' declares 'after {afterDep.Name}', but '{afterDep.Name}' is not a work item in objective '{objective.Name}'",
                        work.Span);
        }

        CheckDependencyGraphIsAcyclic(objective, workByName);
    }

    /// <summary>
    /// Builds the work-item dependency graph — explicit <c>after</c> edges plus edges inferred
    /// from data flow (referencing another work item's result, e.g. <c>gather.output</c> inside
    /// <c>ComposeBrief(gather.output)</c> — AOL §4.6) — and rejects cycles.
    /// </summary>
    private void CheckDependencyGraphIsAcyclic(ObjectiveDecl objective, Dictionary<string, WorkDecl> workByName)
    {
        var edges = new Dictionary<string, List<string>>();
        foreach (var work in objective.WorkItems)
        {
            var deps = new HashSet<string>(work.AfterDependencies.Select(d => d.Name));
            foreach (var arg in work.Arguments)
                foreach (var referenced in ExprWalker.CollectIdentifierNames(arg))
                    if (referenced != work.Name && workByName.ContainsKey(referenced))
                        deps.Add(referenced);
            edges[work.Name] = deps.ToList();
        }

        var state = new Dictionary<string, int>(); // 0 = unvisited, 1 = in progress, 2 = done
        foreach (var work in objective.WorkItems)
        {
            if (!state.ContainsKey(work.Name))
            {
                var cyclePath = FindCycleFrom(work.Name, edges, state);
                if (cyclePath is not null)
                    _diagnostics.ReportError("AOL3005",
                        $"Work items in objective '{objective.Name}' form a dependency cycle: {string.Join(" -> ", cyclePath)}",
                        work.Span);
            }
        }
    }

    /// <summary>Returns the cycle as a path of work-item names if one is reachable from <paramref name="start"/>, else null.</summary>
    private static List<string>? FindCycleFrom(string start, Dictionary<string, List<string>> edges, Dictionary<string, int> state)
    {
        var stack = new List<string>();
        return Visit(start);

        List<string>? Visit(string node)
        {
            state[node] = 1;
            stack.Add(node);
            foreach (var next in edges.GetValueOrDefault(node, []))
            {
                if (!state.TryGetValue(next, out var s))
                {
                    var found = Visit(next);
                    if (found is not null) return found;
                }
                else if (s == 1)
                {
                    int cycleStart = stack.IndexOf(next);
                    return stack.Skip(cycleStart).Append(next).ToList();
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
            return null;
        }
    }

}
