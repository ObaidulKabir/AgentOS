using AgentOS.Language.Syntax;

namespace AgentOS.Language.Ast;

/// <summary>
/// Declaration AST for the language MVP subset (AOL §13). Each node here is meant to map,
/// one declaration to one domain-model definition object (AOL-02, ADR-0011) once the lowering
/// pass (AOL §11) exists; that pass is not implemented yet — this is parsing only.
/// </summary>
public abstract record Declaration(string? DocComment, TextSpan Span);

public sealed record ModuleFile(string ModuleName, IReadOnlyList<ImportDecl> Imports, IReadOnlyList<Declaration> Declarations, TextSpan Span);

public sealed record ImportDecl(string QualifiedName, string? Alias, TextSpan Span);

public sealed record FieldDecl(string Name, TypeRef Type, Expr? DefaultValue, TextSpan Span);

public sealed record TypeDecl(bool IsPublic, string Name, TypeRef? AliasOf, IReadOnlyList<FieldDecl> Fields, string? DocComment, TextSpan Span)
    : Declaration(DocComment, Span);

public sealed record ArtifactDecl(bool IsPublic, string Name, IReadOnlyList<FieldDecl> Fields, string? DocComment, TextSpan Span)
    : Declaration(DocComment, Span);

public sealed record EnumDecl(bool IsPublic, string Name, IReadOnlyList<string> Members, string? DocComment, TextSpan Span)
    : Declaration(DocComment, Span);

/// <summary>One case of a <see cref="UnionDecl"/>: a bare tag (<c>Approved</c>) or one with fields (<c>Rejected(reason: Text)</c>).</summary>
public sealed record UnionCase(string Name, IReadOnlyList<FieldDecl> Fields);

/// <summary><c>union Name { Case1, Case2(field: Type) }</c> (AOL §5.4). Pattern matching over it (<c>match</c>) must be exhaustive.</summary>
public sealed record UnionDecl(bool IsPublic, string Name, IReadOnlyList<UnionCase> Cases, string? DocComment, TextSpan Span)
    : Declaration(DocComment, Span);

public sealed record ParameterDecl(string Name, TypeRef Type, Expr? DefaultValue);

public enum EffectClass { None, ReadInternal, ReadExternal, WriteInternal, WriteExternal }

public sealed record CapabilityDecl(
    bool IsPublic, string Name, IReadOnlyList<ParameterDecl> Parameters, TypeRef ReturnType,
    EffectClass Effects, string? DocComment, TextSpan Span) : Declaration(DocComment, Span);

/// <summary>A single rule inside an <c>autonomy { ... }</c> block (AOL §4.2).</summary>
public enum AutonomyVerdict { Allow, Deny, RequireApproval }
public sealed record AutonomyRule(AutonomyVerdict Verdict, string Action, Expr? Where, TextSpan Span);

public sealed record ModelBinding(IReadOnlyList<ModelRequirement> Requirements, TextSpan Span);
public enum ModelRequirementKind { Require, Prefer }
public sealed record ModelRequirement(ModelRequirementKind Kind, string Name, Expr? Value, TextSpan Span);

/// <summary>A named operating variant of an agent (<c>profile fast { ... }</c>, Domain Model §4.2).</summary>
public sealed record TraitDecl(string Name, ModelBinding? Model, IReadOnlyList<AutonomyRule> Autonomy, TextSpan Span)
    : Declaration(null, Span);

public sealed record AgentProfileDecl(string Name, ModelBinding? Model, IReadOnlyList<AutonomyRule> Autonomy, TextSpan Span);

public sealed record AgentDecl(
    bool IsPublic, string Name, string? ExtendsAgent, IReadOnlyList<string> Traits,
    Expr? Role, IReadOnlyList<string> Provides, IReadOnlyList<string> Uses,
    ModelBinding? Model, IReadOnlyList<AutonomyRule> Autonomy, IReadOnlyList<AgentProfileDecl> Profiles,
    string? DocComment, TextSpan Span) : Declaration(DocComment, Span);

/// <param name="Independence">null, a level like <c>L2</c>, or an <c>independent by X</c> form stored as <c>by X</c> — see Resource &amp; Quality §8.3.</param>
public sealed record CriterionDecl(bool IsMandatory, Expr Check, string? Independence, TextSpan Span);

/// <summary><c>revise</c>, <c>retry</c>, <c>escalate model</c>, <c>reassign</c>, <c>request waiver from role</c>, <c>request human review</c>, <c>fail</c> (Resource &amp; Quality §10.1).</summary>
public sealed record RemediationStep(string Kind, int? MaxAttempts, string? Role, TextSpan Span);

public sealed record ContractDecl(
    bool IsPublic, string Name, IReadOnlyList<ParameterDecl> Parameters, TypeRef SubjectType,
    IReadOnlyList<CriterionDecl> Criteria, IReadOnlyList<RemediationStep> Remediation,
    string? DocComment, TextSpan Span) : Declaration(DocComment, Span);

public enum EvaluatorKind { Extension, Model }

/// <summary><c>implemented by dotnet "Class"</c> (an extension) or <c>judged by model { rubric = ...; model { ... } }</c> (Resource &amp; Quality §8.2).</summary>
public sealed record EvaluatorDecl(
    bool IsPublic, string Name, IReadOnlyList<ParameterDecl> Parameters, TypeRef ReturnType,
    EvaluatorKind Kind, string? Host, string? Implementation, EffectClass Effects,
    Expr? Rubric, ModelBinding? Model, string? DocComment, TextSpan Span) : Declaration(DocComment, Span);

/// <summary><c>given name [: Type] = expr</c> inside a <c>test</c> block (AOL §12.3).</summary>
public sealed record GivenStmt(string Name, TypeRef? Type, Expr Value, TextSpan Span);

/// <summary><c>expect &lt;boolean expr&gt;</c> inside a <c>test</c> block.</summary>
public sealed record ExpectStmt(Expr Condition, TextSpan Span);

/// <summary>
/// A specification test (AOL §12.3). Scope of this implementation: <c>given</c> bindings
/// (including <c>fixture("path.json")</c>, resolved by the test runner, not this AST) and plain
/// boolean <c>expect</c> assertions evaluated by <see cref="Evaluation.Evaluator"/>. The fuller
/// spec's <c>expect X on Y fails require Z</c> form, which would call a declared evaluator or
/// contract by name, is not implemented: declared <c>evaluator</c>/<c>capability</c> names are
/// external (model-judged or host-implemented) and this evaluator cannot invoke them.
/// </summary>
public sealed record TestDecl(string Description, IReadOnlyList<GivenStmt> Givens, IReadOnlyList<ExpectStmt> Expects, TextSpan Span)
    : Declaration(null, Span);

public sealed record InputDecl(string Name, TypeRef Type, Expr? DefaultValue, TextSpan Span);
public sealed record OutputDecl(string Name, TypeRef Type, Expr ValueRef, TextSpan Span);
public sealed record ConfigDecl(string Name, TypeRef Type, Expr? DefaultValue, TextSpan Span);

public enum BudgetDimensionKind { Money, Tokens, Duration, Count }
/// <param name="IsUpperBound"><c>true</c> for <c>&lt;=</c>, <c>false</c> for <c>&gt;=</c> (kept so the source form survives a print/reparse round trip).</param>
public sealed record BudgetLimit(string Dimension, bool IsUpperBound, Expr Limit, TextSpan Span);
public sealed record BudgetDecl(IReadOnlyList<BudgetLimit> Limits, Expr? WarnAt, TextSpan Span);

public sealed record SpaceDecl(string Name, string Pattern, IReadOnlyList<string> Members, TextSpan Span);

/// <summary>
/// One <c>after</c> completion dependency. <paramref name="IsSoft"/> is AOL §4.6's <c>soft</c>
/// flag (AOL §13 grammar: <c>"after" name ["soft"]</c>): a soft dependency is a preferred
/// ordering the scheduler may violate (Domain Model §9, "soft"), not a hard constraint like a
/// plain <c>after</c> or a data-flow-inferred dependency.
/// </summary>
public sealed record WorkDependency(string Name, bool IsSoft);

/// <summary><c>work name = Capability(args) by Assignee [after x [soft]] [accept Contract(args)]</c> (AOL §4.6).</summary>
public sealed record WorkDecl(
    string Name, string CapabilityName, IReadOnlyList<Expr> Arguments, string Assignee,
    IReadOnlyList<WorkDependency> AfterDependencies, Expr? AcceptContract, TextSpan Span);

public enum ObjectiveKind { Achievement, Maintenance, Optimization, Reactive }

public sealed record OutcomeDecl(string Name, Expr Value, Expr? AcceptContract, TextSpan Span);

public sealed record ObjectiveDecl(
    string Name, ObjectiveKind Kind, IReadOnlyList<WorkDecl> WorkItems,
    OutcomeDecl? Outcome, TextSpan Span);

/// <summary>One command statement in a reaction body (AOL §8.2): <c>switch A to profile P</c>, <c>notify X</c>, <c>request revision of W</c>, ...</summary>
public sealed record CommandStmt(string Kind, IReadOnlyList<string> Args, TextSpan Span);

/// <summary><c>on Event.Type [where expr] { commands }</c> (AOL §8).</summary>
public sealed record ReactionDecl(string EventType, Expr? Where, IReadOnlyList<CommandStmt> Commands, TextSpan Span);

/// <summary><c>attempts max N</c> inside an application or policy (ADR-0068). <see cref="MaxAttempts"/> is the total number of tries.</summary>
public sealed record AttemptsLimitDecl(int MaxAttempts, TextSpan Span);

/// <summary><c>policy name { allow|deny|require approval ... [where expr] }</c> (Domain Model §11.2).</summary>
public sealed record PolicyDecl(string Name, IReadOnlyList<AutonomyRule> Rules, TextSpan Span, AttemptsLimitDecl? AttemptsLimit = null);

public enum RequiresKind { Source, Role }

/// <summary><c>requires source docs: DocumentStore</c> or <c>requires role editor</c> (AOL §4.7, Domain Model §3.3): an environment binding the application needs, resolved at deployment, not at compile time — only the name (and, for a source, its declared type) is checked here.</summary>
public sealed record RequiresDecl(RequiresKind Kind, string Name, TypeRef? Type, TextSpan Span);

public sealed record ApplicationDecl(
    string Name, IReadOnlyList<InputDecl> Inputs, IReadOnlyList<OutputDecl> Outputs,
    IReadOnlyList<ConfigDecl> Configs, BudgetDecl? Budget, IReadOnlyList<SpaceDecl> Spaces,
    IReadOnlyList<ObjectiveDecl> Objectives, IReadOnlyList<ReactionDecl> Reactions, IReadOnlyList<PolicyDecl> Policies,
    IReadOnlyList<RequiresDecl> Requires,
    string? DocComment, TextSpan Span,
    AttemptsLimitDecl? AttemptsLimit = null) : Declaration(DocComment, Span);

/// <summary>Where an isolated workspace starts from (ADR-0058, decision 2): a git repo at a pinned commit, or a copied folder.</summary>
public enum WorkspaceSourceKind { Git, Folder }

public sealed record WorkspaceSourceDecl(WorkspaceSourceKind Kind, string Location, string? Commit, TextSpan Span);

public sealed record WorkspaceLimitsDecl(Expr? Memory, Expr? Disk, Expr? Files, TextSpan Span);

/// <summary><c>workspace Name { source git "..." at commit "..." | source folder "..."; image "..."; limits { ... } }</c> (ADR-0058).</summary>
public sealed record WorkspaceDecl(
    bool IsPublic,
    string Name,
    WorkspaceSourceDecl? Source,
    string? Image,
    WorkspaceLimitsDecl? Limits,
    string? DocComment,
    TextSpan Span) : Declaration(DocComment, Span);

/// <summary>One typed, pattern-constrained parameter of a declared command (ADR-0058, decision 4).</summary>
public sealed record CommandParameterDecl(string Name, TypeRef? Type, string? Pattern, TextSpan Span);

public sealed record CommandLimitsDecl(Expr? Cpu, Expr? Memory, Expr? Output, Expr? Timeout, TextSpan Span);

/// <summary><c>command Name in Workspace { run [...]; parameter ...; hosts [...]; timeout ...; limits { ... } }</c> (ADR-0058).</summary>
public sealed record CommandDecl(
    bool IsPublic,
    string Name,
    string WorkspaceName,
    Expr? Run,
    IReadOnlyList<CommandParameterDecl> Parameters,
    Expr? Hosts,
    Expr? Timeout,
    CommandLimitsDecl? Limits,
    string? DocComment,
    TextSpan Span) : Declaration(DocComment, Span);
