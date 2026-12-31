using System.Text.Json.Serialization;

namespace AgentOS.Language.Csm;

/// <summary>
/// The Canonical Specification Model (ADR-0011): one node per AOL declaration (AOL-02), each
/// with a stable <see cref="Id"/>. This is a first, reduced model covering only what the
/// checked MVP subset produces — <c>type</c>/<c>artifact</c>/<c>enum</c>/<c>capability</c>/
/// <c>agent</c>/<c>application</c> — not the full domain model's definition objects.
///
/// <see cref="Id"/> is currently derived from (module, kind, name) — deterministic across
/// recompiles of unchanged source, but NOT yet the rename-surviving identity ADR-0011
/// ultimately requires (that needs an explicit ID scheme or a persisted id map; not
/// implemented yet, and noted as an open gap rather than silently assumed solved).
/// </summary>
public abstract record CsmNode(string Id, string Kind, string Name);

public sealed record CsmTypeRef(string Name, IReadOnlyList<CsmTypeRef> TypeArguments, bool IsOptional, string? RefinementSource);

public sealed record CsmField(string Name, CsmTypeRef Type, string? DefaultValueSource);

public sealed record DataTypeCsm(string Id, string Name, CsmTypeRef? AliasOf, IReadOnlyList<CsmField> Fields)
    : CsmNode(Id, "type", Name);

public sealed record ArtifactTypeCsm(string Id, string Name, IReadOnlyList<CsmField> Fields)
    : CsmNode(Id, "artifact", Name);

public sealed record EnumTypeCsm(string Id, string Name, IReadOnlyList<string> Members)
    : CsmNode(Id, "enum", Name);

public sealed record CsmUnionCase(string Name, IReadOnlyList<CsmField> Fields);

public sealed record UnionTypeCsm(string Id, string Name, IReadOnlyList<CsmUnionCase> Cases)
    : CsmNode(Id, "union", Name);

public sealed record CsmParameter(string Name, CsmTypeRef Type);

public sealed record CapabilityCsm(
    string Id, string Name, IReadOnlyList<CsmParameter> Parameters, CsmTypeRef ReturnType, string Effects)
    : CsmNode(Id, "capability", Name);

public sealed record EvaluatorCsm(
    string Id, string Name, IReadOnlyList<CsmParameter> Parameters, CsmTypeRef ReturnType, string EvaluatorKind,
    string? Host, string? Implementation, string Effects, string? RubricSource,
    IReadOnlyList<CsmModelRequirement> ModelRequirements) : CsmNode(Id, "evaluator", Name);

public sealed record CsmCriterion(bool IsMandatory, string CheckSource, string? Independence);
public sealed record CsmRemediationStep(string Kind, int? MaxAttempts, string? Role);

public sealed record ContractCsm(
    string Id, string Name, IReadOnlyList<CsmParameter> Parameters, CsmTypeRef SubjectType,
    IReadOnlyList<CsmCriterion> Criteria, IReadOnlyList<CsmRemediationStep> Remediation)
    : CsmNode(Id, "contract", Name);

public sealed record CsmModelRequirement(string Kind, string Name, string? ValueSource);

public sealed record CsmAutonomyRule(string Verdict, string Action, string? WhereSource);

public sealed record CsmProfile(string Name, IReadOnlyList<CsmModelRequirement> ModelRequirements, IReadOnlyList<CsmAutonomyRule> Autonomy);

public sealed record CsmCommand(string Kind, IReadOnlyList<string> Args);
public sealed record CsmReaction(string EventType, string? WhereSource, IReadOnlyList<CsmCommand> Commands);
public sealed record CsmPolicy(
    string Name, IReadOnlyList<CsmAutonomyRule> Rules,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxModelCallAttempts = null);

/// <param name="ReplacedTraitToolRules">
/// The 'deny' and 'require approval' rules about tools that a trait brings and the agent does not keep, because it keeps one rule for each
/// action. Traits have no node of their own, so without this a deployment could not see that such a rule was lost (ADR-0064, point 8).
/// Left out when there are none.
/// </param>
public sealed record AgentDefinitionCsm(
    string Id, string Name, string? ExtendsAgentId, IReadOnlyList<string> Traits,
    string? RoleInstructionSource, IReadOnlyList<string> ProvidesCapabilityIds,
    IReadOnlyList<string> Uses, IReadOnlyList<CsmModelRequirement> ModelRequirements,
    IReadOnlyList<CsmAutonomyRule> Autonomy, IReadOnlyList<CsmProfile> Profiles,
    IReadOnlyList<string> TraitIds, IReadOnlyList<CsmAutonomyRule> EffectiveAutonomy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CsmAutonomyRule>? ReplacedTraitToolRules = null) : CsmNode(Id, "agent", Name);

/// <param name="DependsOn">Every dependency, explicit and data-flow-inferred alike — the ordering seed.</param>
/// <param name="SoftDependsOn">
/// The subset of <see cref="DependsOn"/> declared with AOL's <c>after x soft</c> (AOL §4.6):
/// a preferred ordering the scheduler may violate, not a hard constraint. Data-flow-inferred
/// dependencies and plain <c>after x</c> are hard and never appear here.
/// </param>
public sealed record CsmWorkItem(
    string Name, string CapabilityId, IReadOnlyList<string> ArgumentSources, string Assignee,
    IReadOnlyList<string> DependsOn, string? AcceptContractSource,
    IReadOnlyList<string> SoftDependsOn);

public sealed record CsmObjective(
    string Name, string Kind, IReadOnlyList<CsmWorkItem> WorkItems, string? OutcomeName, string? OutcomeSource,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutcomeAcceptContractSource = null);

public sealed record CsmInput(string Name, CsmTypeRef Type, string? DefaultValueSource);
/// <summary>
/// One budget limit. <see cref="IsUpperBound"/> is true for <c>&lt;=</c>, which is a hard cap.
/// A <c>&gt;=</c> limit is a floor and is not a cap.
/// </summary>
public sealed record CsmBudgetLimit(string Dimension, string LimitSource, bool IsUpperBound);
public sealed record CsmRequires(string Kind, string Name, CsmTypeRef? Type);

/// <summary>A collaboration space declared by the application: its pattern and the agents that are its members (ADR-0042).</summary>
public sealed record CsmSpace(string Name, string Pattern, IReadOnlyList<string> Members);

public sealed record ApplicationVersionCsm(
    string Id, string Name, IReadOnlyList<CsmInput> Inputs, IReadOnlyList<CsmBudgetLimit> BudgetLimits,
    IReadOnlyList<CsmObjective> Objectives, IReadOnlyList<CsmReaction> Reactions, IReadOnlyList<CsmPolicy> Policies,
    IReadOnlyList<CsmRequires> Requires, string? BudgetWarnAtSource = null, IReadOnlyList<CsmSpace>? Spaces = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxModelCallAttempts = null)
    : CsmNode(Id, "application", Name);

/// <summary>An isolated workspace declared in AOL (ADR-0058, decision 2).</summary>
public sealed record WorkspaceCsm(
    string Id, string Name, string SourceKind, string SourceLocation, string? SourceCommit,
    string? Image, string? MemoryLimitSource, string? DiskLimitSource, long? FileCountLimit)
    : CsmNode(Id, "workspace", Name);

/// <summary>One parameter of a declared command: its name, type and matching regex pattern (ADR-0058, decision 4).</summary>
public sealed record CsmCommandParameter(string Name, string Type, string Pattern);

/// <summary>One item of a command's <c>run</c> list: fixed text, or, when <see cref="IsParameter"/>, the name of the parameter whose value goes there.</summary>
public sealed record CsmCommandArgument(string Value, bool IsParameter);

/// <summary>A declared command bound to a workspace (ADR-0058, decision 4).</summary>
public sealed record CommandCsm(
    string Id, string Name, string WorkspaceName, IReadOnlyList<CsmCommandArgument> Arguments,
    IReadOnlyList<CsmCommandParameter> Parameters, IReadOnlyList<string> Hosts,
    string? TimeoutSource, string? CpuLimitSource, string? MemoryLimitSource, string? OutputLimitSource)
    : CsmNode(Id, "command", Name);

/// <summary>The compiled result of one module: every CSM node it declares, keyed by stable id.</summary>
public sealed record CompiledModule(string ModuleName, IReadOnlyList<CsmNode> Nodes)
{
    public CsmNode? FindById(string id) => Nodes.FirstOrDefault(n => n.Id == id);
}
