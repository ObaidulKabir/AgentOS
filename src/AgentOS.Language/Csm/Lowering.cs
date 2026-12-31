using AgentOS.Language.Ast;
using AgentOS.Language.Semantics;

namespace AgentOS.Language.Csm;

/// <summary>
/// Lowers a checked <see cref="ModuleFile"/> into the <see cref="CompiledModule"/> (AOL §11,
/// "Lower"). Expressions are not yet serialized as canonical CEL checked-expressions (that is
/// ADR-0035's evaluator/checked-AST concern, not implemented here) — each "*Source" field below
/// is the canonical printed form of that expression (Formatting.ExprPrinter) instead, which is deterministic and
/// independent of source spelling (128k and 128000 lower identically) but still a stopgap, not the final CSM expression representation.
/// </summary>
public sealed class Lowering
{
    private readonly Binder _binder;

    private Lowering(Binder binder)
    {
        _binder = binder;
    }

    public static CompiledModule Lower(ModuleFile module, Binder binder)
    {
        var lowering = new Lowering(binder);
        var nodes = new List<CsmNode>();
        foreach (var decl in module.Declarations)
        {
            CsmNode? node = decl switch
            {
                TypeDecl t => lowering.LowerType(module.ModuleName, t),
                ArtifactDecl a => lowering.LowerArtifact(module.ModuleName, a),
                EnumDecl e => lowering.LowerEnum(module.ModuleName, e),
                UnionDecl u => lowering.LowerUnion(module.ModuleName, u),
                CapabilityDecl c => lowering.LowerCapability(module.ModuleName, c),
                AgentDecl a => lowering.LowerAgent(module.ModuleName, a),
                ContractDecl c => lowering.LowerContract(module.ModuleName, c),
                EvaluatorDecl e => lowering.LowerEvaluator(module.ModuleName, e),
                WorkspaceDecl w => lowering.LowerWorkspace(module.ModuleName, w),
                CommandDecl c => lowering.LowerCommand(module.ModuleName, c),
                ApplicationDecl a => lowering.LowerApplication(module.ModuleName, a),
                TraitDecl => null, // referenced by id from agents that compose with it; not a top-level CSM node of its own
                TestDecl => null, // AOL §12.3: tests are excluded from the deployed package, not lowered
                _ => null, // UnsupportedDecl and anything else the parser could not build
            };
            if (node is not null) nodes.Add(node);
        }
        return new CompiledModule(module.ModuleName, nodes);
    }

    private static string Id(string module, string kind, string name) => $"{module}/{kind}:{name}";
    private static string Slice(Expr expr) => Formatting.ExprPrinter.Print(expr);

    internal static CsmTypeRef LowerTypeRef(TypeRef t) => new(
        t.Name,
        t.TypeArguments.Select(LowerTypeRef).ToList(),
        t.IsOptional,
        t.Refinement is null ? null : Slice(t.Refinement));

    private CsmField LowerField(FieldDecl f) =>
        new(f.Name, LowerTypeRef(f.Type), f.DefaultValue is null ? null : Slice(f.DefaultValue));

    private DataTypeCsm LowerType(string module, TypeDecl t) => new(
        Id(module, "type", t.Name), t.Name,
        t.AliasOf is null ? null : LowerTypeRef(t.AliasOf),
        t.Fields.Select(LowerField).ToList());

    private ArtifactTypeCsm LowerArtifact(string module, ArtifactDecl a) => new(
        Id(module, "artifact", a.Name), a.Name, a.Fields.Select(LowerField).ToList());

    private EnumTypeCsm LowerEnum(string module, EnumDecl e) => new(
        Id(module, "enum", e.Name), e.Name, e.Members);

    private UnionTypeCsm LowerUnion(string module, UnionDecl u) => new(
        Id(module, "union", u.Name), u.Name,
        u.Cases.Select(c => new CsmUnionCase(c.Name, c.Fields.Select(LowerField).ToList())).ToList());

    private CapabilityCsm LowerCapability(string module, CapabilityDecl c) => new(
        Id(module, "capability", c.Name), c.Name,
        c.Parameters.Select(p => new CsmParameter(p.Name, LowerTypeRef(p.Type))).ToList(),
        LowerTypeRef(c.ReturnType), c.Effects.ToString());

    private EvaluatorCsm LowerEvaluator(string module, EvaluatorDecl e) => new(
        Id(module, "evaluator", e.Name), e.Name,
        e.Parameters.Select(p => new CsmParameter(p.Name, LowerTypeRef(p.Type))).ToList(),
        LowerTypeRef(e.ReturnType), e.Kind.ToString(), e.Host, e.Implementation, e.Effects.ToString(),
        e.Rubric is null ? null : Slice(e.Rubric),
        e.Model?.Requirements.Select(r => new CsmModelRequirement(r.Kind.ToString(), r.Name, r.Value is null ? null : Slice(r.Value))).ToList() ?? []);

    private ContractCsm LowerContract(string module, ContractDecl c) => new(
        Id(module, "contract", c.Name), c.Name,
        c.Parameters.Select(p => new CsmParameter(p.Name, LowerTypeRef(p.Type))).ToList(),
        LowerTypeRef(c.SubjectType),
        c.Criteria.Select(k => new CsmCriterion(k.IsMandatory, Slice(k.Check), k.Independence)).ToList(),
        c.Remediation.Select(r => new CsmRemediationStep(r.Kind, r.MaxAttempts, r.Role)).ToList());

    private IReadOnlyList<CsmAutonomyRule> LowerRules(IReadOnlyList<AutonomyRule> rules) =>
        rules.Select(r => new CsmAutonomyRule(r.Verdict.ToString(), r.Action, r.Where is null ? null : Slice(r.Where))).ToList();

    private IReadOnlyList<CsmModelRequirement> LowerModel(ModelBinding? model) =>
        model?.Requirements.Select(r => new CsmModelRequirement(r.Kind.ToString(), r.Name, r.Value is null ? null : Slice(r.Value))).ToList() ?? [];

    private AgentDefinitionCsm LowerAgent(string module, AgentDecl a)
    {
        var providesIds = a.Provides
            .Select(name => _binder.FindCapability(name) is not null ? Id(module, "capability", name) : name)
            .ToList();

        var traitDecls = a.Traits.Select(name => _binder.FindTrait(name)).Where(t => t is not null).Select(t => t!).ToList();
        var baseAgent = a.ExtendsAgent is { } baseName ? _binder.FindAgent(baseName) : null;
        var effective = AutonomyMerge.MergeMostRestrictive(
            [a.Autonomy, .. traitDecls.Select(t => t.Autonomy), baseAgent?.Autonomy ?? []]);
        var kept = LowerRules(effective);
        var replaced = LowerRules(traitDecls.SelectMany(t => t.Autonomy).Where(AutonomyMerge.LimitsTools).ToList()).Except(kept).ToList();

        return new AgentDefinitionCsm(
            Id(module, "agent", a.Name), a.Name,
            a.ExtendsAgent is null ? null : Id(module, "agent", a.ExtendsAgent),
            a.Traits,
            a.Role is null ? null : Slice(a.Role),
            providesIds, a.Uses,
            LowerModel(a.Model),
            LowerRules(a.Autonomy),
            a.Profiles.Select(p => new CsmProfile(p.Name, LowerModel(p.Model), LowerRules(p.Autonomy))).ToList(),
            a.Traits.Select(name => Id(module, "trait", name)).ToList(),
            kept,
            replaced.Count > 0 ? replaced : null);
    }

    private ApplicationVersionCsm LowerApplication(string module, ApplicationDecl app)
    {
        var inputs = app.Inputs.Select(i => new CsmInput(i.Name, LowerTypeRef(i.Type), i.DefaultValue is null ? null : Slice(i.DefaultValue))).ToList();
        var budgetLimits = app.Budget?.Limits
            .Select(l => new CsmBudgetLimit(l.Dimension, Slice(l.Limit), l.IsUpperBound))
            .ToList() ?? [];

        var objectives = app.Objectives.Select(o => LowerObjective(module, o)).ToList();

        var reactions = app.Reactions.Select(r => new CsmReaction(
            r.EventType, r.Where is null ? null : Slice(r.Where),
            r.Commands.Select(c => new CsmCommand(c.Kind, c.Args)).ToList())).ToList();
        var policies = app.Policies.Select(p => new CsmPolicy(p.Name, LowerRules(p.Rules), p.AttemptsLimit?.MaxAttempts)).ToList();
        var requires = app.Requires.Select(r => new CsmRequires(r.Kind.ToString(), r.Name, r.Type is null ? null : LowerTypeRef(r.Type))).ToList();
        var spaces = app.Spaces.Select(space => new CsmSpace(space.Name, space.Pattern, space.Members)).ToList();

        return new ApplicationVersionCsm(Id(module, "application", app.Name), app.Name, inputs, budgetLimits, objectives, reactions, policies, requires,
            app.Budget?.WarnAt is { } warnAt ? Slice(warnAt) : null, spaces, app.AttemptsLimit?.MaxAttempts);
    }

    private CsmObjective LowerObjective(string module, ObjectiveDecl o)
    {
        var workNames = new HashSet<string>(o.WorkItems.Select(w => w.Name));

        var workItems = o.WorkItems.Select(w =>
        {
            var inferred = w.Arguments
                .SelectMany(ExprWalker.CollectIdentifierNames)
                .Where(name => name != w.Name && workNames.Contains(name));
            var afterNames = w.AfterDependencies.Select(d => d.Name);
            var gateInputs = ContractReferences.WorkGateDependencies(w).Where(workNames.Contains);
            var dependsOn = afterNames.Concat(inferred).Concat(gateInputs).Distinct().ToList();
            var softDependsOn = w.AfterDependencies.Where(d => d.IsSoft).Select(d => d.Name).Distinct().ToList();

            string? capabilityId = _binder.FindCapability(w.CapabilityName) is not null
                ? Id(module, "capability", w.CapabilityName)
                : w.CapabilityName;

            return new CsmWorkItem(
                w.Name, capabilityId, w.Arguments.Select(a => Slice(a)).ToList(), w.Assignee,
                dependsOn, w.AcceptContract is null ? null : Slice(w.AcceptContract), softDependsOn);
        }).ToList();

        return new CsmObjective(o.Name, o.Kind.ToString(), workItems,
            o.Outcome?.Name, o.Outcome is null ? null : Slice(o.Outcome.Value),
            o.Outcome?.AcceptContract is { } accept ? Slice(accept) : null);
    }

    private WorkspaceCsm LowerWorkspace(string module, WorkspaceDecl w)
    {
        long? files = w.Limits?.Files is IntLiteralExpr intLit ? intLit.Value : null;
        return new WorkspaceCsm(
            Id(module, "workspace", w.Name),
            w.Name,
            w.Source?.Kind.ToString() ?? "",
            w.Source?.Location ?? "",
            w.Source?.Commit,
            w.Image,
            w.Limits?.Memory is { } mem ? Slice(mem) : null,
            w.Limits?.Disk is { } disk ? Slice(disk) : null,
            files);
    }

    private CommandCsm LowerCommand(string module, CommandDecl c)
    {
        var args = c.Run is ListExpr list
            ? list.Elements.Select(e => e is StringLiteralExpr s ? new CsmCommandArgument(s.Value, false) : new CsmCommandArgument(Slice(e), true)).ToList()
            : [];
        var parameters = c.Parameters
            .Select(p => new CsmCommandParameter(p.Name, p.Type?.Name ?? "", p.Pattern ?? ""))
            .ToList();
        var hosts = c.Hosts is ListExpr hostList
            ? hostList.Elements.OfType<StringLiteralExpr>().Select(s => s.Value).ToList()
            : [];
        var timeout = c.Timeout ?? c.Limits?.Timeout;
        return new CommandCsm(
            Id(module, "command", c.Name),
            c.Name,
            c.WorkspaceName,
            args,
            parameters,
            hosts,
            timeout is null ? null : Slice(timeout),
            c.Limits?.Cpu is { } cpu ? Slice(cpu) : null,
            c.Limits?.Memory is { } mem ? Slice(mem) : null,
            c.Limits?.Output is { } output ? Slice(output) : null);
    }

}
