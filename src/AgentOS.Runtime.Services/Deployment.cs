using System.Globalization;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Runtime.Services;

/// <summary>
/// One application ready to run: its work plan and the admission catalog compiled from its
/// governance (agent autonomy, application policy, model-call budget). Every host builds its
/// catalog here, so <c>aos run --local</c> and the REST API admit commands under the same rules.
/// <see cref="Host"/> is the runtime's own principal; <c>callers</c> may start and cancel executions.
/// </summary>
public sealed record Deployment(
    string ApplicationName,
    TenantId Tenant,
    Principal Host,
    IReadOnlyList<DeclaredWorkItem> Plan,
    AdmissionCatalog Catalog,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Parses, checks and lowers <paramref name="source"/>, then compiles its first application.</summary>
    public static DeploymentCompilation Compile(string source, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers)
    {
        ArgumentNullException.ThrowIfNull(source);
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        if (diagnostics.HasErrors)
        {
            return new DeploymentCompilation(diagnostics, null, "fix the errors above");
        }

        var compiled = Lowering.Lower(module, checker.Binder);
        var plan = DeclaredWork.AchievementPlan(compiled);
        if (plan is null)
        {
            return new DeploymentCompilation(diagnostics, null, "work items have a dependency cycle");
        }

        if (plan.Count == 0)
        {
            return new DeploymentCompilation(diagnostics, null, "module has no achievement work item");
        }

        return new DeploymentCompilation(diagnostics, FromModule(compiled, plan, tenant, host, callers), null);
    }

    public static Deployment FromModule(
        CompiledModule compiled, IReadOnlyList<DeclaredWorkItem> plan, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(callers);

        var known = new List<PrincipalId> { host.Id };
        var grants = new List<Grant>
        {
            new(tenant, host.Id, AdmissionActions.StartExecution),
            new(tenant, host.Id, AdmissionActions.RecordStep),
            new(tenant, host.Id, AdmissionActions.CompleteExecution),
            new(tenant, host.Id, AdmissionActions.FailExecution),
        };
        foreach (var caller in callers)
        {
            known.Add(caller);
            grants.Add(new Grant(tenant, caller, AdmissionActions.StartExecution));
            grants.Add(new Grant(tenant, caller, AdmissionActions.CancelExecution));
        }

        var autonomy = new List<AutonomyConstraint>();
        foreach (var name in plan.Select(item => item.Assignee).Distinct())
        {
            var agent = new PrincipalId(name);
            known.Add(agent);
            grants.Add(new Grant(tenant, agent, AdmissionActions.ModelCall));
            grants.Add(new Grant(tenant, agent, AdmissionActions.PublishArtifact));
            var definition = compiled.Nodes.OfType<AgentDefinitionCsm>().FirstOrDefault(a => a.Name == name);
            foreach (var rule in definition?.EffectiveAutonomy ?? [])
            {
                if (TryGovernedRule(rule.Verdict, rule.Action, rule.WhereSource, out var verdict, out var key))
                {
                    autonomy.Add(new AutonomyConstraint(agent, key, verdict));
                }
            }
        }

        var application = compiled.Nodes.OfType<ApplicationVersionCsm>().First(a => a.Name == plan[0].ApplicationName);
        var policies = new List<PolicyConstraint>();
        foreach (var rule in application.Policies.SelectMany(policy => policy.Rules))
        {
            if (TryGovernedRule(rule.Verdict, rule.Action, rule.WhereSource, out var verdict, out var key))
            {
                policies.Add(new PolicyConstraint(key, verdict));
            }
        }

        var warnings = new List<string>();
        var modelCalls = new List<ModelCallBudgetRule>();
        foreach (var limit in application.BudgetLimits.Where(limit => limit.IsUpperBound))
        {
            if (limit.Dimension != "modelCalls")
            {
                warnings.Add($"budget limit '{limit.Dimension} <= {limit.LimitSource}' is not enforced yet");
                continue;
            }

            var readable = long.TryParse(limit.LimitSource.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hard);
            modelCalls.Add(new ModelCallBudgetRule(readable && hard >= 0 ? hard : null));
        }

        return new Deployment(
            application.Name,
            tenant,
            host,
            plan,
            new AdmissionCatalog(known.Distinct(), grants, autonomy, policies, modelCalls),
            warnings);
    }

    /// <summary>The plan with one pinned offering for every model call (M1/M2: no model selection yet).</summary>
    public IReadOnlyList<PlannedWork> PlanWith(string pinnedOfferingId) =>
        Plan.Select(item => new PlannedWork(
            item.ApplicationName,
            item.WorkItemName,
            item.Assignee,
            item.Instruction,
            item.ArtifactType,
            pinnedOfferingId,
            item.DependsOn,
            item.ArgumentSources)).ToArray();

    private static bool TryGovernedRule(string verdictName, string action, string? where, out AutonomyVerdict verdict, out string key)
    {
        key = "";
        if (!Enum.TryParse(verdictName, out verdict))
        {
            return false;
        }

        var words = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return false;
        }

        // A qualified allow is narrower than its bare key, so installing it as the key would widen it (ADR-0005).
        if (verdict == AutonomyVerdict.Allow && (where is not null || words.Length > 1))
        {
            return false;
        }

        key = words[0];
        return true;
    }
}

/// <summary><see cref="Deployment"/> is null when <see cref="Error"/> says why; <see cref="Diagnostics"/> may hold warnings either way.</summary>
public sealed record DeploymentCompilation(DiagnosticBag Diagnostics, Deployment? Deployment, string? Error);
