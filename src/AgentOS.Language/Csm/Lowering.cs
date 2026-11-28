using AgentOS.Language.Ast;
using AgentOS.Language.Semantics;

namespace AgentOS.Language.Csm;

/// <summary>
/// Lowers a checked <see cref="ModuleFile"/> into the <see cref="CompiledModule"/> (AOL §11,
/// "Lower"). Expressions are not yet serialized as canonical CEL checked-expressions (that is
/// ADR-0035's evaluator/checked-AST concern, not implemented here) — each "*Source" field below
/// is the exact original source-text slice for that expression instead, which is accurate and
/// deterministic but a stopgap, not the final CSM expression representation.
/// </summary>
public sealed class Lowering
{
    private readonly string _source;
    private readonly Binder _binder;

    private Lowering(string source, Binder binder)
    {
        _source = source;
        _binder = binder;
    }

    public static CompiledModule Lower(ModuleFile module, Binder binder, string source)
    {
        var lowering = new Lowering(source, binder);
        var nodes = new List<CsmNode>();
        foreach (var decl in module.Declarations)
        {
            CsmNode? node = decl switch
            {
                TypeDecl t => lowering.LowerType(module.ModuleName, t),
                ArtifactDecl a => lowering.LowerArtifact(module.ModuleName, a),
                EnumDecl e => lowering.LowerEnum(module.ModuleName, e),
                CapabilityDecl c => lowering.LowerCapability(module.ModuleName, c),
                AgentDecl a => lowering.LowerAgent(module.ModuleName, a),
                ApplicationDecl a => lowering.LowerApplication(module.ModuleName, a),
                _ => null, // UnsupportedDecl and anything else the parser could not build
            };
            if (node is not null) nodes.Add(node);
        }
        return new CompiledModule(module.ModuleName, nodes);
    }

    private static string Id(string module, string kind, string name) => $"{module}/{kind}:{name}";
    private string Slice(Syntax.TextSpan span) => _source.Substring(span.Start, Math.Min(span.Length, _source.Length - span.Start));

    private CsmTypeRef LowerTypeRef(TypeRef t) => new(
        t.Name,
        t.TypeArguments.Select(LowerTypeRef).ToList(),
        t.IsOptional,
        t.Refinement is null ? null : Slice(t.Refinement.Span));

    private CsmField LowerField(FieldDecl f) =>
        new(f.Name, LowerTypeRef(f.Type), f.DefaultValue is null ? null : Slice(f.DefaultValue.Span));

    private DataTypeCsm LowerType(string module, TypeDecl t) => new(
        Id(module, "type", t.Name), t.Name,
        t.AliasOf is null ? null : LowerTypeRef(t.AliasOf),
        t.Fields.Select(LowerField).ToList());

    private ArtifactTypeCsm LowerArtifact(string module, ArtifactDecl a) => new(
        Id(module, "artifact", a.Name), a.Name, a.Fields.Select(LowerField).ToList());

    private EnumTypeCsm LowerEnum(string module, EnumDecl e) => new(
        Id(module, "enum", e.Name), e.Name, e.Members);

    private CapabilityCsm LowerCapability(string module, CapabilityDecl c) => new(
        Id(module, "capability", c.Name), c.Name,
        c.Parameters.Select(p => new CsmParameter(p.Name, LowerTypeRef(p.Type))).ToList(),
        LowerTypeRef(c.ReturnType), c.Effects.ToString());

    private AgentDefinitionCsm LowerAgent(string module, AgentDecl a)
    {
        var providesIds = a.Provides
            .Select(name => _binder.FindCapability(name) is not null ? Id(module, "capability", name) : name)
            .ToList();

        return new AgentDefinitionCsm(
            Id(module, "agent", a.Name), a.Name,
            a.ExtendsAgent is null ? null : Id(module, "agent", a.ExtendsAgent),
            a.Traits,
            a.Role is null ? null : Slice(a.Role.Span),
            providesIds, a.Uses,
            a.Model?.Requirements.Select(r => new CsmModelRequirement(r.Kind.ToString(), r.Name, r.Value is null ? null : Slice(r.Value.Span))).ToList()
                ?? [],
            a.Autonomy.Select(r => new CsmAutonomyRule(r.Verdict.ToString(), r.Action, r.Where is null ? null : Slice(r.Where.Span))).ToList());
    }

    private ApplicationVersionCsm LowerApplication(string module, ApplicationDecl app)
    {
        var inputs = app.Inputs.Select(i => new CsmInput(i.Name, LowerTypeRef(i.Type), i.DefaultValue is null ? null : Slice(i.DefaultValue.Span))).ToList();
        var budgetLimits = app.Budget?.Limits.Select(l => new CsmBudgetLimit(l.Dimension, Slice(l.Limit.Span))).ToList() ?? [];

        var objectives = app.Objectives.Select(o => LowerObjective(module, o)).ToList();

        return new ApplicationVersionCsm(Id(module, "application", app.Name), app.Name, inputs, budgetLimits, objectives);
    }

    private CsmObjective LowerObjective(string module, ObjectiveDecl o)
    {
        var workNames = new HashSet<string>(o.WorkItems.Select(w => w.Name));

        var workItems = o.WorkItems.Select(w =>
        {
            var inferred = w.Arguments
                .SelectMany(ExprWalker.CollectIdentifierNames)
                .Where(name => name != w.Name && workNames.Contains(name));
            var dependsOn = w.AfterDependencies.Concat(inferred).Distinct().ToList();

            string? capabilityId = _binder.FindCapability(w.CapabilityName) is not null
                ? Id(module, "capability", w.CapabilityName)
                : w.CapabilityName;

            return new CsmWorkItem(
                w.Name, capabilityId, w.Arguments.Select(a => Slice(a.Span)).ToList(), w.Assignee,
                dependsOn, w.AcceptContract is null ? null : Slice(w.AcceptContract.Span));
        }).ToList();

        return new CsmObjective(o.Name, o.Kind.ToString(), workItems,
            o.Outcome?.Name, o.Outcome is null ? null : Slice(o.Outcome.Value.Value.Span));
    }

}
