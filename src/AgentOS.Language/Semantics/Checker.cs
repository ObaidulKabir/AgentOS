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
                case TraitDecl: break; // structural only; nothing further to resolve
                case TestDecl t: CheckTestDecl(t); break;
                case ApplicationDecl a: CheckApplication(a); break;
            }
        }
    }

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

    private static readonly HashSet<string> KnownEventFamilies =
    [
        "Application", "Deployment", "Execution", "Objective", "WorkItem", "WorkAssigned", "Agent", "AgentInstance",
        "Space", "Member", "Interaction", "Delegation", "Artifact", "Memory", "Context", "Budget", "Allocation",
        "QualityGate", "Evaluation", "Approval", "Permission", "CommandRejected", "Resource", "Timer", "Remediation", "Audit",
    ];

    private void CheckApplication(ApplicationDecl app)
    {
        foreach (var objective in app.Objectives)
            CheckObjective(objective);
        foreach (var reaction in app.Reactions)
            CheckReaction(app, reaction);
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

            foreach (var afterName in work.AfterDependencies)
                if (!workByName.ContainsKey(afterName))
                    _diagnostics.ReportError("AOL3009",
                        $"Work item '{work.Name}' declares 'after {afterName}', but '{afterName}' is not a work item in objective '{objective.Name}'",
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
            var deps = new HashSet<string>(work.AfterDependencies);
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
