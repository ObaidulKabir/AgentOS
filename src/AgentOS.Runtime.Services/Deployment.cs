using System.Globalization;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.EventFabric;
using AgentOS.Gateways.Sandbox;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using AgentOS.Resources;
using AutonomyMerge = AgentOS.Language.Ast.AutonomyMerge;
using LanguageVerdict = AgentOS.Language.Ast.AutonomyVerdict;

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
    /// <summary>The collaboration spaces the application declares; the run defines them after it starts (ADR-0042).</summary>
    public IReadOnlyList<SpaceDefinition> Spaces { get; init; } = [];

    /// <summary>The application's compiled AOL reactions, run by <see cref="ReactionDispatcher"/> (ADR-0047).</summary>
    public IReadOnlyList<CompiledReaction> Reactions { get; init; } = [];

    /// <summary>The profile switches the application makes when spend crosses its soft threshold.</summary>
    public IReadOnlyList<ProfileSwitch> ThresholdSwitches { get; init; } = [];

    /// <summary>How long an execution may take from its start: the smallest <c>wallTime</c> limit the application declares (ADR-0050).</summary>
    public TimeSpan? WallTime { get; init; }

    /// <summary>What the application needs from a model, used when offerings are selected rather than pinned.</summary>
    public ModelNeeds? Models { get; init; }

    /// <summary>The gate each gated work item runs, compiled from its <c>accept</c> (ADR-0044).</summary>
    public IReadOnlyDictionary<string, GateDefinition> Gates { get; init; } = new Dictionary<string, GateDefinition>();

    /// <summary>
    /// Effective model-call attempt limit for this deployment (ADR-0068): the application's declared
    /// <c>attempts max N</c> (or <see cref="StandardLoop.DefaultMaxFailedAttempts"/> when undeclared),
    /// lowered by any policy's <c>attempts max M</c>. A policy never raises the limit.
    /// </summary>
    public int MaxModelCallAttempts { get; init; } = StandardLoop.DefaultMaxFailedAttempts;

    /// <summary>The effective declared attempt limit when the application or a policy declared one; null when undeclared.</summary>
    public int? DeclaredMaxModelCallAttempts { get; init; }

    /// <summary>The declared type of each work item whose answer is checked before it is published (ADR-0065). One that returns text is not listed.</summary>
    public IReadOnlyDictionary<string, DeclaredResult> Results { get; init; } = new Dictionary<string, DeclaredResult>();

    /// <summary>The outcome an execution must reach, recorded when it starts and judged by its contract, if it has one (ADR-0063).</summary>
    public OutcomeCheck? Outcome { get; init; }

    /// <summary>Every contract the quality engine runs: the work items' gates, then the outcome's.</summary>
    public IEnumerable<GateDefinition> Contracts => Outcome?.Contract is { } contract ? Gates.Values.Append(contract) : Gates.Values;

    /// <summary>The quality engine: a system principal separate from every agent, which records every gate result (ADR-0044).</summary>
    public static Principal QualityEngine { get; } = new(new PrincipalId(QualityGates.EnginePrincipal), CommandOrigin.System);

    /// <summary>Who the application's reactions act as. They pass admission like any other command (AOL-07).</summary>
    public static Principal Reactor(string applicationName) =>
        ReactionDispatcher.ReactorPrincipal(applicationName);

    /// <summary>Parses, checks and lowers <paramref name="source"/>, then compiles its first application.</summary>
    /// <param name="quality">Evaluator bindings, calibration records and judge offerings for the application's gates (ADR-0044).</param>
    /// <param name="boundRoles">
    /// The roles this environment binds to principals or groups, for an application name (ADR-0046); each other role the
    /// application requires is reported.
    /// </param>
    public static DeploymentCompilation Compile(
        string source, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers, QualitySetup? quality = null, Func<string, IReadOnlySet<string>>? boundRoles = null)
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

        return FromCompiled(Lowering.Lower(module, checker.Binder), tenant, host, callers, quality, boundRoles, diagnostics);
    }

    /// <summary>
    /// Compiles the first application of a module that is already lowered, such as one a host read from a package's CSM
    /// (ADR-0045). Deployment checks it against this environment exactly as it checks one compiled from source.
    /// </summary>
    public static DeploymentCompilation FromCompiled(
        CompiledModule compiled, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers, QualitySetup? quality = null,
        Func<string, IReadOnlySet<string>>? boundRoles = null) =>
        FromCompiled(compiled, tenant, host, callers, quality, boundRoles, new DiagnosticBag());

    private static DeploymentCompilation FromCompiled(
        CompiledModule compiled, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers, QualitySetup? quality, Func<string, IReadOnlySet<string>>? boundRoles,
        DiagnosticBag diagnostics)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        var plan = DeclaredWork.AchievementPlan(compiled);
        if (plan is null)
        {
            return new DeploymentCompilation(diagnostics, null, "work items have a dependency cycle");
        }

        if (plan.Count == 0)
        {
            return new DeploymentCompilation(diagnostics, null, "module has no achievement work item");
        }

        try
        {
            return new DeploymentCompilation(diagnostics, FromModule(compiled, plan, tenant, host, callers, quality, boundRoles), null);
        }
        catch (DeploymentRefusedException ex)
        {
            return new DeploymentCompilation(diagnostics, null, ex.Message);
        }
    }

    public static Deployment FromModule(
        CompiledModule compiled, IReadOnlyList<DeclaredWorkItem> plan, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers,
        QualitySetup? quality = null, Func<string, IReadOnlySet<string>>? boundRoles = null)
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
            new(tenant, host.Id, AdmissionActions.WorkRepair),
            new(tenant, QualityEngine.Id, AdmissionActions.QualityVerdict),
            new(tenant, QualityEngine.Id, AdmissionActions.ModelCall),
        };
        known.Add(QualityEngine.Id);
        foreach (var caller in callers)
        {
            known.Add(caller);
            grants.Add(new Grant(tenant, caller, AdmissionActions.StartExecution));
            grants.Add(new Grant(tenant, caller, AdmissionActions.CancelExecution));
            grants.Add(new Grant(tenant, caller, AdmissionActions.ReadExecution));
            // Answering still needs the question's role, which the access registry binds (ADR-0056, decision 10).
            grants.Add(new Grant(tenant, caller, AdmissionActions.Answer));
        }

        var warnings = new List<string>();
        // A 'deny' or 'require approval' about tools that would not protect stops the deployment (ADR-0064, point 8).
        var refused = new List<string>();
        var capabilities = compiled.Nodes.OfType<CapabilityCsm>().Select(capability => capability.Name).ToHashSet(StringComparer.Ordinal);
        var approvalRules = new List<(string Rule, string Role)>();
        var autonomy = new List<AutonomyConstraint>();
        var assignmentSpend = new List<AssignmentSpendRule>();
        foreach (var name in plan.Select(item => item.Assignee).Distinct())
        {
            var agent = new PrincipalId(name);
            known.Add(agent);
            grants.Add(new Grant(tenant, agent, AdmissionActions.ModelCall));
            grants.Add(new Grant(tenant, agent, AdmissionActions.PublishArtifact));
            grants.Add(new Grant(tenant, agent, AdmissionActions.Message));
            grants.Add(new Grant(tenant, agent, AdmissionActions.CapabilityInvoke));
            grants.Add(new Grant(tenant, agent, AdmissionActions.WorkSplit));
            grants.Add(new Grant(tenant, agent, AdmissionActions.Ask));
            grants.Add(new Grant(tenant, agent, AdmissionActions.CommandRun));
            var definition = compiled.Nodes.OfType<AgentDefinitionCsm>().FirstOrDefault(a => a.Name == name);
            if (definition is not null)
            {
                UnappliedRules.OfAgent(compiled, definition, warnings);
            }

            capabilities.UnionWith(definition?.Uses ?? []);
            foreach (var rule in definition?.EffectiveAutonomy ?? [])
            {
                if (Enum.TryParse<LanguageVerdict>(rule.Verdict, out var ruleVerdict) && AutonomyMerge.ActionKey(ruleVerdict, rule.Action) == "spend")
                {
                    var limit = ruleVerdict == LanguageVerdict.Allow ? AutonomyMerge.AssignmentSpendLimit(rule.Action, rule.WhereSource is not null) : null;
                    assignmentSpend.Add(new AssignmentSpendRule(agent, limit));
                    if (limit is null)
                    {
                        warnings.Add($"agent '{name}' has an unreadable assignment spend limit '{rule.Action}'; its model calls are refused at the budget stage. Use 'allow spend <= N USD per assignment' without a condition.");
                    }

                    continue;
                }

                if (TryGovernedRule(rule.Verdict, rule.Action, rule.WhereSource, quoted => $"autonomy rule {quoted} of agent '{name}'", isPolicy: false, warnings, refused,
                    out var verdict, out var key, out var bound, out var role, out var askTimeout, out var approvalTimeout))
                {
                    autonomy.Add(new AutonomyConstraint(agent, key, verdict, bound, role, askTimeout, approvalTimeout));
                    if (verdict == AutonomyVerdict.RequireApproval)
                    {
                        var spoken = $"autonomy rule 'require approval {rule.Action}{(rule.WhereSource is null ? "" : " where " + rule.WhereSource)}' of agent '{name}'";
                        approvalRules.Add((spoken, role ?? "approver"));
                    }
                }
            }

            if (definition is not null)
            {
                UnappliedRules.OfTools(compiled, definition, autonomy.Where(rule => rule.Agent == agent).ToArray(), capabilities, warnings, refused);
            }
        }

        var application = compiled.Nodes.OfType<ApplicationVersionCsm>().First(a => a.Name == plan[0].ApplicationName);
        var rolesBoundHere = boundRoles?.Invoke(application.Name);
        foreach (var role in application.Requires.Where(requires => requires.Kind == "Role" && rolesBoundHere?.Contains(requires.Name) != true))
        {
            warnings.Add($"role '{role.Name}' that application '{application.Name}' requires has no binding here, so approvals, waivers and notifications that name it reach no one");
        }

        UnappliedRules.OfApplication(compiled, application, warnings);

        var policies = new List<PolicyConstraint>();
        foreach (var rule in application.Policies.SelectMany(policy => policy.Rules))
        {
            if (TryGovernedRule(rule.Verdict, rule.Action, rule.WhereSource, quoted => $"policy rule {quoted} of application '{application.Name}'", isPolicy: true, warnings, refused,
                out var verdict, out var key, out _, out var role, out _, out var approvalTimeout))
            {
                policies.Add(new PolicyConstraint(key, verdict, role, approvalTimeout));
                if (verdict == AutonomyVerdict.RequireApproval)
                {
                    var spoken = $"policy rule 'require approval {rule.Action}{(rule.WhereSource is null ? "" : " where " + rule.WhereSource)}' of application '{application.Name}'";
                    approvalRules.Add((spoken, role ?? "approver"));
                }
            }
        }

        UnappliedRules.OfToolPolicies(application, capabilities, warnings);

        // ADR-0056 decision 7 (AC-6): a 'require approval' rule whose role is bound to no one fails deployment, naming both the rule and the role.
        if (rolesBoundHere is not null)
        {
            refused.AddRange(approvalRules
                .Where(entry => !rolesBoundHere.Contains(entry.Role))
                .Select(entry => $"{entry.Rule} names role '{entry.Role}', which is bound to no one in this deployment"));
        }

        if (refused.Count > 0)
        {
            throw new DeploymentRefusedException(string.Join("; ", refused));
        }

        var modelCalls = new List<ModelCallBudgetRule>();
        var money = new List<MoneyBudgetRule>();
        var tokens = new List<TokenBudgetRule>();
        TimeSpan? wallTime = null;
        foreach (var limit in application.BudgetLimits.Where(limit => limit.IsUpperBound))
        {
            if (limit.Dimension == "money")
            {
                money.Add(new MoneyBudgetRule(ParseUsd(limit.LimitSource)));
                continue;
            }

            if (limit.Dimension == "tokens")
            {
                tokens.Add(new TokenBudgetRule(ParseTokens(limit.LimitSource)));
                continue;
            }

            if (limit.Dimension == "wallTime")
            {
                // A limit may name an input. An execution carries one text input, so any other input has its declared default.
                var named = application.Inputs.FirstOrDefault(input => input.Name == limit.LimitSource.Trim());
                if (ParseDuration(named is null ? limit.LimitSource : named.DefaultValueSource) is { } allowed)
                {
                    wallTime = wallTime is { } smaller && smaller < allowed ? smaller : allowed;
                }
                else
                {
                    warnings.Add($"budget limit '{limit.Dimension} <= {limit.LimitSource}' is not enforced: it needs a duration, or an input whose default is one");
                }

                continue;
            }

            if (limit.Dimension != "modelCalls")
            {
                warnings.Add($"budget limit '{limit.Dimension} <= {limit.LimitSource}' is not enforced yet");
                continue;
            }

            var readable = long.TryParse(limit.LimitSource.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hard);
            modelCalls.Add(new ModelCallBudgetRule(readable && hard >= 0 ? hard : null));
        }

        var reactor = Reactor(application.Name);
        known.Add(reactor.Id);
        grants.Add(new Grant(tenant, reactor.Id, AdmissionActions.SwitchProfile));
        grants.Add(new Grant(tenant, reactor.Id, AdmissionActions.CancelExecution));
        grants.Add(new Grant(tenant, host.Id, AdmissionActions.RecordBudget));
        grants.Add(new Grant(tenant, host.Id, AdmissionActions.Allocate));
        grants.Add(new Grant(tenant, host.Id, AdmissionActions.DefineSpace));
        grants.Add(new Grant(tenant, host.Id, AdmissionActions.SetTimer));
        grants.Add(new Grant(tenant, host.Id, AdmissionActions.FireTimer));
        var profiles = compiled.Nodes.OfType<AgentDefinitionCsm>()
            .SelectMany(agent => agent.Profiles.Select(profile => new DeclaredProfile(agent.Name, profile.Name)))
            .ToList();
        var warnAt = ParseShare(application.BudgetWarnAtSource);
        if (application.BudgetWarnAtSource is not null && warnAt is null)
        {
            warnings.Add($"'warn at {application.BudgetWarnAtSource}' is not a percentage, so no threshold is raised");
        }

        var reactions = ReactionCompiler.Compile(application.Name, application.Reactions, profiles, warnAt, warnings);
        var switches = reactions
            .Where(reaction => reaction.MatchesEvent(EventTypes.BudgetThresholdReached) && reaction.Guard.IsEvaluable)
            .SelectMany(reaction => reaction.Statements)
            .Select(statement => statement.Action)
            .OfType<SwitchProfileAction>()
            .Select(action => new ProfileSwitch(action.Agent, action.Profile))
            .Distinct()
            .ToList();
        var results = DeclaredResult.Of(compiled, plan, warnings);
        DeclaredResult.WarnOfUnreadableFields(plan, results, warnings);
        var (gates, outcome) = QualityGates.Build(compiled, plan, quality ?? QualitySetup.Empty, results, warnings);

        var spaces = compiled.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault()?.Spaces
            ?.Select(space => new SpaceDefinition(space.Name, space.Pattern, space.Members)).ToArray() ?? [];
        var (maxModelCallAttempts, declaredMaxAttempts) = EffectiveAttemptsLimit(application);
        var declaredCommands = compiled.Nodes.OfType<CommandCsm>()
            .Select(cmd => new DeclaredCommand(
                cmd.Name,
                cmd.WorkspaceName,
                cmd.Arguments.Select(a => new DeclaredCommandArgument(a.Value, a.IsParameter)).ToArray(),
                cmd.Parameters.Select(p => new DeclaredCommandParameter(p.Name, p.Type, p.Pattern)).ToArray(),
                cmd.Hosts,
                SandboxPlatformLimits.TryParseDuration(cmd.TimeoutSource, out var timeout) ? timeout : null,
                SandboxPlatformLimits.TryParseCpu(cmd.CpuLimitSource, out var cpu) ? cpu : null,
                SandboxPlatformLimits.TryParseSizeBytes(cmd.MemoryLimitSource, out var mem) ? mem : null,
                SandboxPlatformLimits.TryParseSizeBytes(cmd.OutputLimitSource, out var output) ? output : null))
            .ToArray();

        return new Deployment(
            application.Name,
            tenant,
            host,
            plan,
            new AdmissionCatalog(known.Distinct(), grants, autonomy, policies, modelCalls, money, warnAt, profiles, tokens: tokens, commands: declaredCommands, assignmentSpend: assignmentSpend),
            warnings)
        {
            Reactions = reactions,
            WallTime = wallTime,
            ThresholdSwitches = switches,
            Spaces = spaces,
            Models = ModelNeeds.From(compiled, plan),
            Gates = gates,
            Results = results,
            Outcome = outcome,
            Commands = RunnableCommands(compiled, warnings),
            MaxModelCallAttempts = maxModelCallAttempts,
            DeclaredMaxModelCallAttempts = declaredMaxAttempts,
        };
    }

    private static (int Effective, int? Declared) EffectiveAttemptsLimit(ApplicationVersionCsm application)
    {
        var policyLimits = application.Policies
            .Where(policy => policy.MaxModelCallAttempts is >= 1)
            .Select(policy => policy.MaxModelCallAttempts!.Value)
            .ToArray();
        var hasDeclared = application.MaxModelCallAttempts is >= 1 || policyLimits.Length > 0;
        var effective = application.MaxModelCallAttempts is >= 1
            ? application.MaxModelCallAttempts.Value
            : StandardLoop.DefaultMaxFailedAttempts;
        foreach (var policyLimit in policyLimits)
        {
            if (policyLimit < effective)
            {
                effective = policyLimit;
            }
        }

        return (effective, hasDeclared ? effective : null);
    }

    /// <summary>The declared commands with the limits they run under (ADR-0058, decisions 4 and 6). A limit the application leaves out gets a default.</summary>
    private static RunnableCommand[] RunnableCommands(CompiledModule compiled, List<string> warnings)
    {
        var workspaces = compiled.Nodes.OfType<WorkspaceCsm>().ToDictionary(node => node.Name, node => new SandboxWorkspace(
            node.Name,
            node.SourceKind == nameof(WorkspaceSourceKind.Git) ? WorkspaceSourceKind.Git : WorkspaceSourceKind.Folder,
            node.SourceLocation,
            node.SourceCommit,
            node.Image,
            SandboxPlatformLimits.TryParseSizeBytes(node.MemoryLimitSource, out var memory) ? memory : CommandDefaults.MemoryBytes,
            SandboxPlatformLimits.TryParseSizeBytes(node.DiskLimitSource, out var disk) ? disk : CommandDefaults.DiskBytes,
            node.FileCountLimit ?? CommandDefaults.Files), StringComparer.Ordinal);
        var commands = new List<RunnableCommand>();
        foreach (var node in compiled.Nodes.OfType<CommandCsm>())
        {
            if (!workspaces.TryGetValue(node.WorkspaceName, out var workspace))
            {
                continue;
            }

            if (node.Hosts.Count > 0)
            {
                warnings.Add($"command '{node.Name}' names hosts, and commands run without a network until the egress proxy is built (ADR-0058, decision 13), so it reaches none");
            }

            var output = SandboxPlatformLimits.TryParseSizeBytes(node.OutputLimitSource, out var bytes) ? bytes : CommandDefaults.OutputChars;
            if (output > AdmissionPipeline.MaxCommandOutputChars)
            {
                warnings.Add($"command '{node.Name}' may keep {node.OutputLimitSource} of output, and the journal keeps at most {AdmissionPipeline.MaxCommandOutputChars} characters of it");
            }

            var ownMemory = SandboxPlatformLimits.TryParseSizeBytes(node.MemoryLimitSource, out var limit) ? limit : workspace.MemoryBytes;
            commands.Add(new RunnableCommand(
                node.Name,
                workspace,
                node.Arguments.Select(argument => new DeclaredCommandArgument(argument.Value, argument.IsParameter)).ToArray(),
                node.Parameters.Select(parameter => new DeclaredCommandParameter(parameter.Name, parameter.Type, parameter.Pattern)).ToArray(),
                SandboxPlatformLimits.TryParseDuration(node.TimeoutSource, out var timeout) ? timeout : CommandDefaults.Timeout,
                SandboxPlatformLimits.TryParseCpu(node.CpuLimitSource, out var cpus) ? cpus : CommandDefaults.Cpus,
                Math.Min(ownMemory, workspace.MemoryBytes),
                (int)Math.Clamp(output, CommandDefaults.MinOutputChars, AdmissionPipeline.MaxCommandOutputChars)));
        }

        return [.. commands];
    }

    /// <summary>The commands the application declares, ready for a sandbox (ADR-0058). An agent is offered only those its rules let it ask for.</summary>
    public IReadOnlyList<RunnableCommand> Commands { get; init; } = [];

    /// <summary>Reads "80%" as 0.8; anything outside 0% to 100% is null.</summary>
    private static decimal? ParseShare(string? source)
    {
        var text = source?.Trim();
        return text is not null && text.EndsWith('%')
            && decimal.TryParse(text[..^1].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent)
            && percent is > 0 and <= 100
            ? percent / 100m
            : null;
    }

    /// <summary>The plan with one pinned offering for every model call (M1/M2: no model selection yet).</summary>
    /// <param name="reserveUsd">The requested reservation before a model call is sent. If omitted, use a share of the application's limit, also counting judges. An agent's default is at most its own readable assignment cap.</param>
    /// <param name="offerings">When present, each work item carries that catalog's fallback chains (ADR-0048).</param>
    public IReadOnlyList<PlannedWork> PlanWith(
        string pinnedOfferingId, decimal? reserveUsd = null, IReadOnlyDictionary<(string Agent, string Profile), string>? profileOfferings = null,
        OfferingCatalog? offerings = null)
    {
        var reserve = reserveUsd ?? ShareOfMoneyLimit();
        var chains = FallbackChainsOf(offerings);
        var types = Results.ToDictionary(entry => entry.Key, entry => (IDeclaredResult)entry.Value, StringComparer.Ordinal);
        return Plan.Select(item => new PlannedWork(
            item.ApplicationName,
            item.WorkItemName,
            item.Assignee,
            item.Instruction,
            item.ArtifactType,
            pinnedOfferingId,
            item.DependsOn,
            item.ArgumentSources,
            reserve,
            profileOfferings?.Where(entry => entry.Key.Agent == item.Assignee)
                .ToDictionary(entry => entry.Key.Profile, entry => entry.Value, StringComparer.Ordinal), item.AgentUses?.Where(tool => Catalog.MayCall(new PrincipalId(item.Assignee), tool)).ToArray(), Gates.GetValueOrDefault(item.WorkItemName),
            Catalog.SplitDepthFor(new PrincipalId(item.Assignee)) > 0,
            chains,
            OutputLimitsOf(offerings),
            Catalog.AskRoleFor(new PrincipalId(item.Assignee)) is not null,
            Commands.Where(command => Catalog.MayRun(new PrincipalId(item.Assignee), command.Name)).ToArray() is { Length: > 0 } allowed ? allowed : null,
            item.Parameters,
            item.TextInputs,
            types.TryGetValue(item.WorkItemName, out var type) ? new DeclaredAnswer(type, QualityGates.EnginePrincipal) : null,
            types.Count > 0 ? types : null,
            AgentReserveUsd: reserveUsd is null && Catalog.AssignmentSpendHardLimit(new PrincipalId(item.Assignee)) is { } cap
                ? Math.Min(cap, reserve ?? cap)
                : null,
            MaxFailedAttempts: DeclaredMaxModelCallAttempts)).ToArray();
    }

    /// <summary>The outcome as a run checks it. Each judge call reserves what a work item's call does (see <see cref="PlanWith"/>).</summary>
    public OutcomeCheck? OutcomeWith(decimal? reserveUsd = null, OfferingCatalog? offerings = null) =>
        Outcome is null ? null : Outcome with
        {
            ReserveUsd = reserveUsd ?? ShareOfMoneyLimit(),
            OutputLimits = OutputLimitsOf(offerings),
            MaxFailedAttempts = DeclaredMaxModelCallAttempts,
        };

    /// <summary>Maximum output tokens by offering id, from the offerings catalog.</summary>
    public static IReadOnlyDictionary<string, long>? OutputLimitsOf(OfferingCatalog? offerings)
    {
        if (offerings is null)
        {
            return null;
        }

        var limits = offerings.Offerings
            .Where(offering => offering.MaxOutputTokens is > 0)
            .ToDictionary(offering => offering.Id, offering => offering.MaxOutputTokens!.Value, StringComparer.Ordinal);
        return limits.Count == 0 ? null : limits;
    }

    /// <summary>Fallback offering ids by starting offering id (ADR-0048).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>>? FallbackChainsOf(OfferingCatalog? offerings)
    {
        if (offerings is null)
        {
            return null;
        }

        var chains = offerings.Offerings
            .Where(offering => offering.FallbackChain is { Count: > 0 })
            .ToDictionary(offering => offering.Id, offering => offering.FallbackChain!, StringComparer.Ordinal);
        return chains.Count == 0 ? null : chains;
    }

    private decimal? ShareOfMoneyLimit()
    {
        var hard = Catalog.SmallestMoneyHardLimit;
        if (hard is null || Plan.Count == 0)
        {
            return null;
        }

        // A contract's model evaluations are model calls too (ADR-0044, ADR-0063), so each one takes a share.
        var calls = Plan.Count + Contracts.Sum(contract => contract.Criteria.Count(criterion => criterion.Evaluation is ModelEvaluation));
        return decimal.Round(hard.Value / calls, 2, MidpointRounding.ToZero);
    }

    /// <summary>Reads a duration written as a number and a unit (for example "30 min"); anything else is null.</summary>
    public static TimeSpan? ParseDuration(string? source)
    {
        var parts = (source ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !decimal.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var count))
        {
            return null;
        }

        var ticks = parts[1] switch
        {
            "ms" => TimeSpan.TicksPerMillisecond,
            "sec" => TimeSpan.TicksPerSecond,
            "min" => TimeSpan.TicksPerMinute,
            "hour" or "hours" => TimeSpan.TicksPerHour,
            "day" or "days" => TimeSpan.TicksPerDay,
            _ => 0L,
        };
        return ticks == 0 || count > long.MaxValue / ticks ? null : TimeSpan.FromTicks((long)(count * ticks));
    }

    /// <summary>Reads a money limit written as a non-negative amount in USD (for example "10 USD"); anything else is null.</summary>
    public static decimal? ParseUsd(string source)
    {
        var text = source.Trim();
        if (!text.EndsWith(" USD", StringComparison.Ordinal))
        {
            return null;
        }

        return decimal.TryParse(text[..^4].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var usd) && usd >= 0
            ? usd
            : null;
    }

    /// <summary>Reads a token limit as a non-negative whole number, with an optional "tokens" suffix. Anything else is null.</summary>
    public static long? ParseTokens(string source)
    {
        var text = source.Trim();
        if (text.EndsWith("tokens", StringComparison.Ordinal))
        {
            text = text[..^"tokens".Length].Trim();
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= 0
            ? count
            : null;
    }

    /// <summary>
    /// Installs a rule only when admission enforces its action (ADR-0037). A rule that is accepted
    /// but not enforced is reported in <paramref name="warnings"/>, so its author is never led to
    /// think it is checked. A 'deny' or 'require approval' about tools goes to <paramref name="refused"/> instead, and stops the deployment.
    /// <paramref name="describe"/> names the quoted rule and its owner.
    /// </summary>
    private static bool TryGovernedRule(
        string verdictName, string action, string? where, Func<string, string> describe, bool isPolicy, List<string> warnings, List<string> refused, out AutonomyVerdict verdict, out string key, out int? bound,
        out string? role, out TimeSpan? askTimeout, out TimeSpan? approvalTimeout)
    {
        key = "";
        bound = null;
        role = null;
        askTimeout = null;
        approvalTimeout = null;
        if (!Enum.TryParse(verdictName, out verdict))
        {
            return false;
        }

        var rule = describe($"'{Spoken(verdict)} {action}{(where is null ? "" : " where " + where)}'");
        if (verdict == AutonomyVerdict.RequireApproval && !Checker.TryReadApprovalRule(action, out action, out role, out approvalTimeout))
            throw new InvalidOperationException($"{rule} has an invalid approval deadline.");

        var resolved = AutonomyActions.Resolve(action);
        switch (resolved.Enforcement)
        {
            case VerbEnforcement.Budget:
                warnings.Add($"{rule} is not enforced yet: assignment spend limits belong in an agent's autonomy block");
                return false;
            case VerbEnforcement.NotYet when verdict != AutonomyVerdict.Allow && resolved.Key == AdmissionActions.CapabilityInvoke:
                refused.Add($"{rule} cannot be enforced, so it would not protect: {resolved.Limit}");
                return false;
            case VerbEnforcement.NotYet:
                warnings.Add($"{rule} is not enforced yet: {resolved.Limit ?? $"no admitted command is checked as '{resolved.Key}'"}");
                return false;
            case VerbEnforcement.Unknown:
                warnings.Add($"{rule} names no known action and is ignored");
                return false;
        }

        // A split or delegate allow must carry its depth: without one it would allow nothing, so it is reported, not dropped (ADR-0043, ADR-0051).
        if (resolved.Key is AdmissionActions.WorkSplit or AdmissionActions.Delegate && verdict == AutonomyVerdict.Allow && resolved.Bound is null)
        {
            warnings.Add(resolved.Key == AdmissionActions.WorkSplit
                ? $"{rule} is not installed: a split needs a depth, written 'allow split depth <= N'"
                : $"{rule} is not installed: a delegation needs a depth, written 'allow delegate depth <= N'");
            return false;
        }

        // An ask allow must name who answers: without a role it would ask no one, so it is reported, not dropped (ADR-0056).
        if (resolved.Key == AdmissionActions.Ask && verdict == AutonomyVerdict.Allow && resolved.Role is null)
        {
            warnings.Add($"{rule} is not installed: a question needs a role to answer it, written 'allow ask by role <role>'");
            return false;
        }

        // A qualified allow is narrower than its bare key, so installing it as the key would widen it (ADR-0005).
        var qualified = where is not null || action.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 1;
        // An allow for one recipient, tool or command is exact unless it also names a condition, which the key cannot express. A bounded allow
        // carries its narrowing in the bound, so it installs with it.
        if (verdict == AutonomyVerdict.Allow && qualified
            && (where is not null || (resolved.Bound is null && resolved.Role is null && !resolved.Key!.Contains(':', StringComparison.Ordinal))))
        {
            // An agent is denied what nothing allows; a policy allows what it does not deny. So the same loss reads differently.
            warnings.Add($"{rule} is not installed, so it {(isPolicy ? "limits" : "allows")} nothing: {Unread(resolved.Verb, where)}");
            return false;
        }

        // A deny or an approval is installed under its bare key when its qualifier or condition cannot be checked, which is
        // wider than what was written. That is the safe side (ADR-0005), but its author has to be told.
        if (verdict != AutonomyVerdict.Allow && qualified
            && (where is not null || !resolved.Key!.Contains(':', StringComparison.Ordinal)))
        {
            var whole = resolved.Verb == "call" && resolved.Key != AdmissionActions.ModelCall ? action : resolved.Verb;
            warnings.Add($"{rule} applies to every '{whole}': {Unread(resolved.Verb, where)}");
        }
        else if (!isPolicy && verdict == AutonomyVerdict.Allow && resolved.Key == AdmissionActions.Delegate)
        {
            warnings.Add($"{rule} has no effect yet: the rule is checked, but a run gives an agent no way to delegate");
        }

        key = resolved.Key!;
        bound = resolved.Bound;
        role ??= resolved.Role;
        askTimeout = resolved.AskTimeout;
        return true;
    }

    private static string Unread(string verb, string? where) =>
        where is null ? $"only '{verb}' as a whole is checked" : "its condition is not evaluated yet";

    private static string Spoken(AutonomyVerdict verdict) => verdict switch
    {
        AutonomyVerdict.Deny => "deny",
        AutonomyVerdict.RequireApproval => "require approval",
        _ => "allow",
    };
}

/// <summary>Raised when a module cannot be deployed in this environment (for example an unbound approval role, ADR-0056 decision 7).</summary>
public sealed class DeploymentRefusedException(string message) : InvalidOperationException(message);

/// <summary><see cref="Deployment"/> is null when <see cref="Error"/> says why; <see cref="Diagnostics"/> may hold warnings either way.</summary>
public sealed record DeploymentCompilation(DiagnosticBag Diagnostics, Deployment? Deployment, string? Error);
