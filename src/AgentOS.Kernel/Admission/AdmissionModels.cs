using AgentOS.Abstractions;
using AgentOS.Kernel.State;

using AgentOS.Kernel.Access;

namespace AgentOS.Kernel.Admission;

/// <summary>
/// Fixed stage order from Runtime §4.1. Later stages may be added only by an ADR; this list
/// already contains the ones M2 will enforce, so callers can record a decision against them now.
/// </summary>
public enum AdmissionStage
{
    Envelope = 1,
    Deduplication = 2,
    Authentication = 3,
    Permission = 4,
    StateValidity = 5,
    Autonomy = 6,
    Policy = 7,
    Budget = 8,
    ApprovalRouting = 9,
    Apply = 10,
}

public enum StageOutcome
{
    Passed,
    Deferred,
    Rejected,
}

public sealed record StageTrace(AdmissionStage Stage, string Rule, StageOutcome Outcome);

/// <summary>
/// What admission decided. <see cref="Duplicate"/> means the tenant and idempotency key were
/// already decided: <see cref="Accepted"/>, <see cref="DecidingStage"/>, <see cref="Rule"/> and
/// <see cref="Message"/> are that earlier decision, and no new event was written.
/// <see cref="State"/> is the execution after this call's commit, or null when the caller must
/// not be shown it (a forbidden or unauthenticated command) or when no execution exists.
/// On a duplicate of an admitted command, <see cref="State"/> is the execution as it is now,
/// which may have moved on since the original decision. <see cref="IsRetryableConflict"/> means
/// the command lost a revision race: nothing was written, the key is still free, and
/// <see cref="State"/> is the current execution to retry against.
/// </summary>
public sealed record AdmissionResult(
    bool Accepted,
    bool Duplicate,
    AdmissionStage DecidingStage,
    string Rule,
    string? RejectionCode,
    string Message,
    ExecutionState? State,
    IReadOnlyList<StageTrace> Trace)
{
    public bool IsRetryableConflict =>
        !Accepted && !Duplicate && Rule is "revision-mismatch" or "concurrent-modification";

    /// <summary>
    /// A governance stage (who may do what) refused the command. The decision is remembered
    /// under its key, so re-sending the command returns it again: work that needs it cannot finish.
    /// </summary>
    public bool IsGovernanceRejection =>
        !Accepted && (DecidingStage is AdmissionStage.Authentication or AdmissionStage.Permission
            or AdmissionStage.Autonomy or AdmissionStage.Policy or AdmissionStage.Budget
            || RejectionCode is "approval-refused" or "approval-expired");
}

/// <summary>
/// Who may issue which action in which tenant, on which resources, until when, and on whose authority (Domain Model §11.3,
/// ADR-0005, ADR-0046). Grants are never inferred from being a known principal. <see cref="Resource"/> is a
/// <see cref="ResourcePattern"/>; a grant with no expiry does not expire, and one with no grantor was installed by the host
/// or its bootstrap file. Conditions are not represented: a grant that has them is refused when it is loaded.
/// </summary>
public sealed record Grant(
    TenantId Tenant, PrincipalId Principal, string Action, string Resource = ResourcePattern.Any, DateTimeOffset? Expires = null,
    PrincipalId? Grantor = null)
{
    /// <summary>Whether the grant holds at <paramref name="now"/> for a request that names any of <paramref name="resources"/>.</summary>
    public bool Permits(IReadOnlyCollection<string> resources, DateTimeOffset now) =>
        (Expires is null || now < Expires) && resources.Any(resource => ResourcePattern.Matches(Resource, resource));
}

/// <summary>
/// The resources a grant can name (ADR-0046): <c>*</c> for all, a kind such as <c>execution:*</c>, or one resource such as
/// <c>application:MarketBrief</c>. A start names its application and its execution; every other command names its execution,
/// because admission decides permission before it reads the execution (ADR-0004); a read names both.
/// </summary>
public static class ResourcePattern
{
    public const string Any = "*";

    public static string Application(string name) => "application:" + name;

    public static string Execution(string id) => "execution:" + id;

    /// <summary><c>*</c>, <c>kind:*</c> or <c>kind:name</c>, where a kind is lowercase letters and a name has no <c>*</c>.</summary>
    public static bool IsValid(string pattern)
    {
        if (pattern == Any)
        {
            return true;
        }

        var colon = pattern.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == pattern.Length - 1 || !pattern[..colon].All(char.IsAsciiLetterLower))
        {
            return false;
        }

        var name = pattern[(colon + 1)..];
        return name == Any || !name.Contains('*', StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="pattern"/> names <paramref name="resource"/>.</summary>
    public static bool Matches(string pattern, string resource) =>
        pattern == Any
        || pattern == resource
        || (pattern.EndsWith(":*", StringComparison.Ordinal) && resource.StartsWith(pattern[..^1], StringComparison.Ordinal));

    /// <summary>Whether every resource <paramref name="inner"/> names is also named by <paramref name="outer"/>.</summary>
    public static bool Covers(string outer, string inner) =>
        outer == Any || (inner != Any && Matches(outer, inner));
}

/// <summary>
/// One unconditional autonomy rule for an agent. An allow that depends on a <c>where</c>
/// expression is not represented here: the host must not install an allow it cannot evaluate.
/// A deny is installed even when it has a condition, because dropping it would widen the boundary.
/// </summary>
/// <summary>
/// One autonomy rule for an agent. <see cref="Limit"/> is a bound the rule carries, such as the depth in
/// <c>allow split depth &lt;= 1</c> (ADR-0043); a rule without one means what it always meant. <see cref="Role"/> is the role an
/// <c>allow ask by role</c> rule names: who may answer the agent's questions (ADR-0056, decision 8).
/// </summary>
public sealed record AutonomyConstraint(
    PrincipalId Agent, string ActionKey, AutonomyVerdict Verdict, int? Limit = null, string? Role = null,
    TimeSpan? AskTimeout = null, TimeSpan? ApprovalTimeout = null);

/// <summary>How large splits may grow (ADR-0043 decision 10). Catalog values, so a deployment can change them.</summary>
public sealed record SplitLimits(int MaxItemsPerSplit = 10, int MaxItemsPerExecution = 50)
{
    public static SplitLimits Default { get; } = new();
}

/// <summary>Built-in tools whose effect is itself an admitted command, so the runtime records their answers directly (ADR-0043).</summary>
public static class BuiltInTools
{
    public const string Split = "split";

    /// <summary>Asks a person a question; its effect is an admitted <c>AskQuestion</c> (ADR-0056, decision 8).</summary>
    public const string AskPerson = "ask_person";

    /// <summary>Runs a declared command in the execution's workspace; its effect is an admitted <c>RunCommand</c> (ADR-0058).</summary>
    public const string RunCommand = "run_command";

    /// <summary>Marks a journaled command as started, in a row of its own beside the command's (ADR-0058, decision 5).</summary>
    public static string StartedKey(string callKey) => callKey + ":started";

    /// <summary>
    /// A command that was refused has its refusal recorded this way; the result of one that was admitted never is. For any other tool, only
    /// the refusal of a call that was never admitted is recorded this way (ADR-0064, point 7).
    /// </summary>
    public static bool AnswersByRecord(string tool) => tool is Split or AskPerson or RunCommand;
}

/// <summary>
/// One unconditional application policy rule. Rules from every policy are combined and the
/// most restrictive wins: deny, then require-approval, then allow (Domain Model §11.5).
/// An action with no policy rule is allowed. An allow that depends on a <c>where</c> expression
/// is not installed, because that condition is not evaluated yet. <see cref="Role"/> names the
/// role that may decide when <see cref="Verdict"/> is <see cref="AutonomyVerdict.RequireApproval"/> (ADR-0056).
/// </summary>
public sealed record PolicyConstraint(string ActionKey, AutonomyVerdict Verdict, string? Role = null, TimeSpan? ApprovalTimeout = null);

/// <summary>
/// One application limit on model calls. A null <see cref="HardLimit"/> means the source
/// could not be read as a whole number, so the limit must not be dropped.
/// </summary>
public sealed record ModelCallBudgetRule(long? HardLimit);

/// <summary>
/// One application limit on money, in USD. Each model call reserves its worst-case cost before it is sent, and
/// the reservation counts toward the limit until the call is settled (ADR-0007). A null <see cref="HardLimitUsd"/>
/// means the limit could not be read, so calls are refused rather than allowed.
/// </summary>
public sealed record MoneyBudgetRule(decimal? HardLimitUsd);

/// <summary>
/// One agent's hard limit on model-call spend in USD per assignment. A null limit represents an
/// unreadable declaration: reservations for that agent must fail closed.
/// </summary>
public sealed record AssignmentSpendRule(PrincipalId Agent, decimal? HardLimitUsd);

/// <summary>
/// One application limit on tokens. Each model call reserves its worst case before it is sent, and the
/// reservation counts until the call settles at the tokens the provider reported (ADR-0007). A null
/// <see cref="HardLimit"/> means the limit could not be read, so calls are refused rather than allowed.
/// </summary>
public sealed record TokenBudgetRule(long? HardLimit);

/// <summary>A profile an agent declares, which it may be switched to.</summary>
public sealed record DeclaredProfile(string Agent, string Profile);

public enum ModelCallBudgetDecision
{
    NoLimit,
    Reserve,
    Exhausted,
    Unevaluable,
}

public enum PolicyDecision
{
    Allow,
    Deny,
    RequireApproval,
}

public enum AutonomyVerdict
{
    Allow,
    Deny,
    RequireApproval,
}

public static class AdmissionActions
{
    public const string StartExecution = "execution.start";

    /// <summary>Reading an execution, its events and its event stream. Not a command: the API checks it (ADR-0046).</summary>
    public const string ReadExecution = "execution.read";
    public const string CancelExecution = "execution.cancel";
    public const string PublishArtifact = "artifact.publish";
    public const string ModelCall = "model.call";
    public const string RecordStep = "step.record";
    public const string CompleteExecution = "execution.complete";
    public const string FailExecution = "execution.fail";

    /// <summary>Setting and cancelling durable timers (ADR-0050).</summary>
    public const string SetTimer = "timer.set";
    public const string FireTimer = "timer.fire";
    public const string RecordBudget = "budget.record";
    public const string SwitchProfile = "agent.switch-profile";
    public const string Allocate = "resource.allocate";
    public const string CapabilityInvoke = "capability.invoke";
    public const string DefineSpace = "space.define";
    /// <summary>Splitting an agent's own work item (ADR-0037, ADR-0043).</summary>
    public const string WorkSplit = "work.split";
    /// <summary>Adding the work item that repairs a rejected outcome: the runtime's own action (ADR-0063, point 10).</summary>
    public const string WorkRepair = "work.repair";

    /// <summary>Delegating an open work item to another agent in a shared space (ADR-0051). Accepting one is checked under the same key.</summary>
    public const string Delegate = "coordination.delegate";
    /// <summary>Recording criterion results and gate verdicts: the quality engine's own action (ADR-0044).</summary>
    public const string QualityVerdict = "quality.verdict";
    /// <summary>The bare action for posting an interaction: a grant to post at all (ADR-0042).</summary>
    public const string Message = "coordination.message";

    /// <summary>An agent asking a person a question (ADR-0056, decision 8). AOL writes it <c>allow ask by role &lt;role&gt;</c>.</summary>
    public const string Ask = "human.ask";
    /// <summary>A person answering an agent's question (ADR-0056, decision 10).</summary>
    public const string Answer = "human.answer";
    /// <summary>A person deciding a parked approval request (ADR-0056, decision 3).</summary>
    public const string DecideApproval = "approval.decide";

    /// <summary>Running a declared command in an isolated workspace (ADR-0058, decision 5).</summary>
    public const string CommandRun = "command.run";
    /// <summary>Reading files inside a declared workspace (ADR-0058, decision 5).</summary>
    public const string ReadInternal = "read.internal";
    /// <summary>Writing files inside a declared workspace (ADR-0058, decision 5).</summary>
    public const string WriteInternal = "write.internal";

    /// <summary>The autonomy action for messaging one recipient. Autonomy is checked per recipient (ADR-0042).</summary>
    public static string MessageTo(string recipient) => Message + ":" + recipient;
    /// <summary>The autonomy/policy action for calling one tool (ADR-0064, point 1).</summary>
    public static string InvokeTool(string toolName) => CapabilityInvoke + ":" + toolName;
    /// <summary>The autonomy/policy action for running one declared command (ADR-0058, decision 5).</summary>
    public static string RunCommand(string commandName) => CommandRun + ":" + commandName;
    /// <summary>The autonomy/policy action for reading one declared workspace (ADR-0058, decision 5).</summary>
    public static string ReadWorkspace(string workspaceName) => ReadInternal + ":" + workspaceName;
    /// <summary>The autonomy/policy action for writing one declared workspace (ADR-0058, decision 5).</summary>
    public static string WriteWorkspace(string workspaceName) => WriteInternal + ":" + workspaceName;

    /// <summary>
    /// The action for every tool or every command, when <paramref name="actionKey"/> names one of them; otherwise null. A rule for all of
    /// them also applies to each one (ADR-0058, ADR-0064). A message has no such action: only a rule for its recipient is checked.
    /// </summary>
    public static string? WholeOf(string actionKey)
    {
        ArgumentNullException.ThrowIfNull(actionKey);
        return actionKey.StartsWith(CapabilityInvoke + ":", StringComparison.Ordinal) ? CapabilityInvoke
            : actionKey.StartsWith(CommandRun + ":", StringComparison.Ordinal) ? CommandRun
            : null;
    }

    /// <summary>Whether a rule installed under <paramref name="ruleKey"/> applies to <paramref name="actionKey"/>.</summary>
    public static bool Governs(string ruleKey, string actionKey) => ruleKey == actionKey || ruleKey == WholeOf(actionKey);
}

/// <summary>The effect classes a capability may declare (AOL §4.3; ADR-0039).</summary>
public static class CapabilityEffects
{
    public static readonly IReadOnlyList<string> All =
        ["none", "read.internal", "read.external", "write.internal", "write.external"];

    /// <summary>
    /// Marks a tool request that the runtime answered because the call was refused, so nothing was sent (ADR-0064, point 7). No capability
    /// may declare it and no call is admitted with it, so a tool's own answer can never pass for the runtime's.
    /// </summary>
    public const string NotSent = "not-sent";
}

public enum AutonomyDecision
{
    Allow,
    Deny,
    RequireApproval,
    DefaultDeny,
}

/// <summary>
/// An external agent the deployment declared (ADR-0055): its name, the skill it may be used for, the price reserved for each
/// task, and the SHA-256 of the Agent Card read at deployment.
/// </summary>
public sealed record DeclaredExternalAgent(string Name, string Skill, decimal PricePerTaskUsd, string CardHash);

/// <summary>One parameter of a declared command: its name, scalar type and regex pattern (ADR-0058, decision 4).</summary>
public sealed record DeclaredCommandParameter(string Name, string Type, string Pattern);

/// <summary>One item of a declared command's argument list: fixed text, or, when <see cref="IsParameter"/>, the name of the parameter whose value goes there.</summary>
public sealed record DeclaredCommandArgument(string Value, bool IsParameter);

/// <summary>A command declared by the application for isolated execution (ADR-0058, decisions 4 and 5).</summary>
public sealed record DeclaredCommand(
    string Name,
    string Workspace,
    IReadOnlyList<DeclaredCommandArgument> Arguments,
    IReadOnlyList<DeclaredCommandParameter> Parameters,
    IReadOnlyList<string>? Hosts = null,
    TimeSpan? Timeout = null,
    decimal? CpuLimit = null,
    long? MemoryLimitBytes = null,
    long? OutputLimitBytes = null);

public sealed class AdmissionCatalog
{
    private readonly HashSet<PrincipalId> _known;
    private readonly HashSet<Grant> _grants;
    private readonly List<AutonomyConstraint> _autonomy;
    private readonly List<PolicyConstraint> _policies;
    private readonly List<ModelCallBudgetRule> _modelCalls;
    private readonly List<MoneyBudgetRule> _money;
    private readonly Dictionary<PrincipalId, decimal?> _assignmentSpend;
    private readonly List<TokenBudgetRule> _tokens;
    private readonly decimal? _warnAt;
    private readonly HashSet<DeclaredProfile> _profiles;
    private readonly AccessRegistry? _access;
    private readonly Dictionary<string, DeclaredExternalAgent> _externalAgents;
    private readonly Dictionary<string, DeclaredCommand> _commands;

    public AdmissionCatalog(
        IEnumerable<PrincipalId> knownPrincipals,
        IEnumerable<Grant> grants,
        IEnumerable<AutonomyConstraint>? autonomy = null,
        IEnumerable<PolicyConstraint>? policies = null,
        IEnumerable<ModelCallBudgetRule>? modelCalls = null,
        IEnumerable<MoneyBudgetRule>? money = null,
        decimal? warnAt = null,
        IEnumerable<DeclaredProfile>? profiles = null,
        SplitLimits? splits = null,
        AccessRegistry? access = null,
        IEnumerable<TokenBudgetRule>? tokens = null,
        IEnumerable<DeclaredExternalAgent>? externalAgents = null,
        TimeSpan? questionTimeout = null,
        TimeSpan? approvalTimeout = null,
        IEnumerable<DeclaredCommand>? commands = null,
        IEnumerable<AssignmentSpendRule>? assignmentSpend = null)
    {
        ArgumentNullException.ThrowIfNull(knownPrincipals);
        ArgumentNullException.ThrowIfNull(grants);
        _known = knownPrincipals.ToHashSet();
        _grants = grants.ToHashSet();
        _autonomy = autonomy?.ToList() ?? [];
        _policies = policies?.ToList() ?? [];
        _modelCalls = modelCalls?.ToList() ?? [];
        _money = money?.ToList() ?? [];
        _assignmentSpend = (assignmentSpend ?? []).GroupBy(rule => rule.Agent).ToDictionary(
            group => group.Key,
            group => group.Any(rule => rule.HardLimitUsd is null or < 0) ? null : group.Min(rule => rule.HardLimitUsd));
        _tokens = tokens?.ToList() ?? [];
        _warnAt = warnAt;
        _profiles = profiles?.ToHashSet() ?? [];
        Splits = splits ?? SplitLimits.Default;
        _access = access;
        _externalAgents = (externalAgents ?? []).ToDictionary(agent => agent.Name, StringComparer.Ordinal);
        _commands = (commands ?? []).ToDictionary(cmd => cmd.Name, StringComparer.Ordinal);
        QuestionTimeout = questionTimeout ?? TimeSpan.FromHours(1);
        ArgumentOutOfRangeException.ThrowIfLessThan(QuestionTimeout, TimeSpan.FromMilliseconds(1), nameof(questionTimeout));
        ApprovalTimeout = approvalTimeout ?? TimeSpan.FromHours(24);
        ArgumentOutOfRangeException.ThrowIfLessThan(ApprovalTimeout, TimeSpan.FromMilliseconds(1), nameof(approvalTimeout));
    }

    /// <summary>This catalog, with callers registered in <paramref name="access"/> known and granted as it says (ADR-0046).</summary>
    public AdmissionCatalog WithAccess(AccessRegistry access) =>
        new(_known, _grants, _autonomy, _policies, _modelCalls, _money, _warnAt, _profiles, Splits, access ?? throw new ArgumentNullException(nameof(access)), _tokens,
            _externalAgents.Values, QuestionTimeout, ApprovalTimeout, _commands.Values, AssignmentSpendRules());

    /// <summary>This catalog, with the external agents the deployment's agents file names (ADR-0055).</summary>
    public AdmissionCatalog WithExternalAgents(IEnumerable<DeclaredExternalAgent> agents) =>
        new(_known, _grants, _autonomy, _policies, _modelCalls, _money, _warnAt, _profiles, Splits, _access, _tokens,
            agents ?? throw new ArgumentNullException(nameof(agents)), QuestionTimeout, ApprovalTimeout, _commands.Values, AssignmentSpendRules());

    /// <summary>This catalog, with the declared commands compiled from the application (ADR-0058).</summary>
    public AdmissionCatalog WithCommands(IEnumerable<DeclaredCommand> commands) =>
        new(_known, _grants, _autonomy, _policies, _modelCalls, _money, _warnAt, _profiles, Splits, _access, _tokens,
            _externalAgents.Values, QuestionTimeout, ApprovalTimeout, commands ?? throw new ArgumentNullException(nameof(commands)), AssignmentSpendRules());

    private IEnumerable<AssignmentSpendRule> AssignmentSpendRules() =>
        _assignmentSpend.Select(rule => new AssignmentSpendRule(rule.Key, rule.Value));

    /// <summary>The declared external agent with this name, or null when the deployment names none (ADR-0055).</summary>
    public DeclaredExternalAgent? ExternalAgent(string name) => _externalAgents.GetValueOrDefault(name);

    /// <summary>The declared command with this name, or null when the application declares none (ADR-0058).</summary>
    public DeclaredCommand? Command(string name) => _commands.GetValueOrDefault(name);

    /// <summary>How large splits may grow in this deployment (ADR-0043).</summary>
    public SplitLimits Splits { get; }

    /// <summary>The deployment's question deadline when its ask rule does not specify one (ADR-0056).</summary>
    public TimeSpan QuestionTimeout { get; }

    /// <summary>The deployment's default deadline for a parked approval (ADR-0056).</summary>
    public TimeSpan ApprovalTimeout { get; }

    /// <summary>
    /// The deepest level an agent's splits may reach (ADR-0043 decision 4): 0 unless its autonomy allows <c>work.split</c>.
    /// When several allow rules carry a depth, the smallest wins (ADR-0005). An allow with no depth allows nothing.
    /// </summary>
    public int SplitDepthFor(PrincipalId agent) => DepthFor(agent, AdmissionActions.WorkSplit);

    /// <summary>
    /// The deepest delegation chain an agent may start (ADR-0051, rule 4): 0 unless its autonomy allows <c>coordination.delegate</c>.
    /// When several allow rules carry a depth, the smallest wins, as for splits.
    /// </summary>
    public int DelegateDepthFor(PrincipalId agent) => DepthFor(agent, AdmissionActions.Delegate);

    private int DepthFor(PrincipalId agent, string actionKey) =>
        AutonomyFor(agent, actionKey) != AutonomyDecision.Allow
            ? 0
            : _autonomy.Where(rule => rule.Agent == agent && rule.ActionKey == actionKey && rule.Verdict == AutonomyVerdict.Allow)
                .Select(rule => rule.Limit ?? 0).DefaultIfEmpty(0).Min();

    /// <summary>
    /// Whether <paramref name="delegatee"/> would hold authority over the work that <paramref name="delegator"/> lacks (ADR-0051, rule 3;
    /// ADR-0005). Each grant of the delegatee in force now must be covered by a grant of the delegator. Each action the delegatee is
    /// allowed must be allowed to the delegator, and the delegatee's depth for it must not exceed the delegator's. A delegatee with an
    /// allow and no depth, where the delegator has one, counts as wider. A delegatee allowed every tool or command is also compared for each one
    /// that a rule of either agent names, because the delegator may be denied that one.
    /// </summary>
    public bool WidensAuthority(TenantId tenant, PrincipalId delegator, PrincipalId delegatee, DateTimeOffset now)
    {
        var delegatorGrants = _grants.Concat(_access?.GrantsOf(tenant, delegator) ?? [])
            .Where(grant => grant.Tenant == tenant && grant.Principal == delegator)
            .ToArray();
        var grantWidens = _grants.Concat(_access?.GrantsOf(tenant, delegatee) ?? [])
            .Where(grant => grant.Tenant == tenant && grant.Principal == delegatee && (grant.Expires is null || now < grant.Expires))
            .Any(grant => !delegatorGrants.Any(own => own.Action == grant.Action && own.Permits([grant.Resource], now)));
        if (grantWidens)
        {
            return true;
        }

        var named = _autonomy
            .Where(rule => (rule.Agent == delegatee || rule.Agent == delegator)
                && AdmissionActions.WholeOf(rule.ActionKey) is not null && AutonomyFor(delegatee, rule.ActionKey) == AutonomyDecision.Allow)
            .Select(rule => rule.ActionKey);
        return _autonomy
            .Where(rule => rule.Agent == delegatee && rule.Verdict == AutonomyVerdict.Allow)
            .Select(rule => rule.ActionKey)
            .Concat(named)
            .Distinct()
            .Any(key => AutonomyFor(delegator, key) != AutonomyDecision.Allow
                || (SmallestLimit(delegator, key) is { } bound && (SmallestLimit(delegatee, key) is not { } delegateeBound || delegateeBound > bound)));
    }

    private int? SmallestLimit(PrincipalId agent, string actionKey) =>
        _autonomy
            .Where(rule => rule.Agent == agent && rule.ActionKey == actionKey && rule.Verdict == AutonomyVerdict.Allow && rule.Limit is not null)
            .Select(rule => rule.Limit)
            .Min();

    /// <summary>
    /// The role that may answer an agent's questions: the one its <c>allow ask by role</c> rule names, or null when it may not ask
    /// (ADR-0056, decision 8). When rules name more than one role, the first in ordinal order is used, so the choice never varies.
    /// </summary>
    public string? AskRoleFor(PrincipalId agent) =>
        AutonomyFor(agent, AdmissionActions.Ask) != AutonomyDecision.Allow
            ? null
            : _autonomy.Where(rule => rule.Agent == agent && rule.ActionKey == AdmissionActions.Ask && rule.Verdict == AutonomyVerdict.Allow && rule.Role is not null)
                .Select(rule => rule.Role!).Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>For the selected role, the shortest matching question deadline wins.</summary>
    public TimeSpan AskTimeoutFor(PrincipalId agent, string role) =>
        _autonomy.Where(rule => rule.Agent == agent && rule.ActionKey == AdmissionActions.Ask && rule.Verdict == AutonomyVerdict.Allow && rule.Role == role)
            .Select(rule => rule.AskTimeout ?? QuestionTimeout).DefaultIfEmpty(QuestionTimeout).Min();

    /// <summary>Whether <paramref name="principal"/> is bound to <paramref name="role"/> of <paramref name="application"/> in the access registry (ADR-0046).</summary>
    public bool HoldsRole(TenantId tenant, string application, string role, PrincipalId principal) =>
        _access?.HoldsRole(tenant, application, role, principal) == true;

    /// <summary>A principal the deployment declared, or one registered in the tenant (ADR-0046).</summary>
    public bool IsKnown(TenantId tenant, PrincipalId principal) =>
        _known.Contains(principal) || _access?.Principal(tenant, principal) is not null;

    /// <summary>Whether a grant of <paramref name="action"/> holds at <paramref name="now"/> for any of the resources a request names.</summary>
    public bool HasGrant(TenantId tenant, PrincipalId principal, string action, IReadOnlyCollection<string> resources, DateTimeOffset now) =>
        _grants.Concat(_access?.GrantsOf(tenant, principal) ?? [])
            .Any(grant => grant.Tenant == tenant && grant.Principal == principal && grant.Action == action && grant.Permits(resources, now));

    /// <summary>
    /// Deny wins, then require-approval, then allow. An agent with no matching allow is denied. For one tool or one command, the rules for
    /// all of them count too, so the strictest holds (ADR-0005, ADR-0058, ADR-0064).
    /// </summary>
    public AutonomyDecision AutonomyFor(PrincipalId agent, string actionKey)
    {
        var rules = _autonomy.Where(rule => rule.Agent == agent && AdmissionActions.Governs(rule.ActionKey, actionKey)).ToArray();
        if (rules.Any(rule => rule.Verdict == AutonomyVerdict.Deny))
        {
            return AutonomyDecision.Deny;
        }

        if (rules.Any(rule => rule.Verdict == AutonomyVerdict.RequireApproval))
        {
            return AutonomyDecision.RequireApproval;
        }

        if (rules.Any(rule => rule.Verdict == AutonomyVerdict.Allow))
        {
            return AutonomyDecision.Allow;
        }

        return AutonomyDecision.DefaultDeny;
    }

    /// <summary>True when an agent may ask for a command: its autonomy allows it, perhaps after an approval, and no policy denies it.</summary>
    public bool MayRun(PrincipalId agent, string commandName) =>
        MayAskFor(agent, AdmissionActions.RunCommand(commandName));

    /// <summary>The same for a tool: one that is denied, or that no rule allows, is not offered to the model (ADR-0064, point 1).</summary>
    public bool MayCall(PrincipalId agent, string toolName) =>
        MayAskFor(agent, AdmissionActions.InvokeTool(toolName));

    private bool MayAskFor(PrincipalId agent, string actionKey) =>
        AutonomyFor(agent, actionKey) is AutonomyDecision.Allow or AutonomyDecision.RequireApproval && PolicyFor(actionKey) != PolicyDecision.Deny;

    /// <summary>
    /// Deny wins over require-approval, which wins over allow. No rule allows the action. For one tool or one command, the rules for all of
    /// them count too.
    /// </summary>
    public PolicyDecision PolicyFor(string actionKey)
    {
        var rules = _policies.Where(rule => AdmissionActions.Governs(rule.ActionKey, actionKey)).ToArray();
        if (rules.Any(rule => rule.Verdict == AutonomyVerdict.Deny))
        {
            return PolicyDecision.Deny;
        }

        if (rules.Any(rule => rule.Verdict == AutonomyVerdict.RequireApproval))
        {
            return PolicyDecision.RequireApproval;
        }

        return PolicyDecision.Allow;
    }

    /// <summary>The role named on the agent's <c>require approval</c> rule for <paramref name="actionKey"/>, or null if unnamed.</summary>
    public string? AutonomyApprovalRoleFor(PrincipalId agent, string actionKey) =>
        _autonomy.FirstOrDefault(rule => rule.Agent == agent && rule.ActionKey == actionKey && rule.Verdict == AutonomyVerdict.RequireApproval && !string.IsNullOrWhiteSpace(rule.Role))?.Role;

    /// <summary>The role named on the policy's <c>require approval</c> rule for <paramref name="actionKey"/>, or null if unnamed.</summary>
    public string? PolicyApprovalRoleFor(string actionKey) =>
        _policies.FirstOrDefault(rule => rule.ActionKey == actionKey && rule.Verdict == AutonomyVerdict.RequireApproval && !string.IsNullOrWhiteSpace(rule.Role))?.Role;

    public TimeSpan AutonomyApprovalTimeoutFor(PrincipalId agent, string actionKey, string? role) =>
        _autonomy.Where(rule => rule.Agent == agent && rule.ActionKey == actionKey && rule.Verdict == AutonomyVerdict.RequireApproval && rule.Role == role)
            .Select(rule => rule.ApprovalTimeout ?? ApprovalTimeout).DefaultIfEmpty(ApprovalTimeout).Min();

    public TimeSpan PolicyApprovalTimeoutFor(string actionKey, string? role) =>
        _policies.Where(rule => rule.ActionKey == actionKey && rule.Verdict == AutonomyVerdict.RequireApproval && rule.Role == role)
            .Select(rule => rule.ApprovalTimeout ?? ApprovalTimeout).DefaultIfEmpty(ApprovalTimeout).Min();

    /// <summary>
    /// Who approves an agent's action, and by when. For one tool or one command, the rules for all of them count too: its own rule names the
    /// role first, and the shortest deadline of the rules that role answers wins (ADR-0056, ADR-0058, ADR-0064).
    /// </summary>
    public (string? Role, TimeSpan Timeout) AutonomyApprovalFor(PrincipalId agent, string actionKey)
    {
        if (AdmissionActions.WholeOf(actionKey) is null)
        {
            var role = AutonomyApprovalRoleFor(agent, actionKey);
            return (role, AutonomyApprovalTimeoutFor(agent, actionKey, role));
        }

        return ApprovalForOne(actionKey, _autonomy.Where(rule => rule.Agent == agent && rule.Verdict == AutonomyVerdict.RequireApproval)
            .Select(rule => (rule.ActionKey, rule.Role, rule.ApprovalTimeout)));
    }

    /// <summary>The same for the application's policy rules.</summary>
    public (string? Role, TimeSpan Timeout) PolicyApprovalFor(string actionKey)
    {
        if (AdmissionActions.WholeOf(actionKey) is null)
        {
            var role = PolicyApprovalRoleFor(actionKey);
            return (role, PolicyApprovalTimeoutFor(actionKey, role));
        }

        return ApprovalForOne(actionKey, _policies.Where(rule => rule.Verdict == AutonomyVerdict.RequireApproval)
            .Select(rule => (rule.ActionKey, rule.Role, rule.ApprovalTimeout)));
    }

    private (string? Role, TimeSpan Timeout) ApprovalForOne(string actionKey, IEnumerable<(string ActionKey, string? Role, TimeSpan? Timeout)> rules)
    {
        var matching = rules.Where(rule => AdmissionActions.Governs(rule.ActionKey, actionKey))
            .OrderBy(rule => rule.ActionKey == actionKey ? 0 : 1).ToArray();
        var role = matching.Select(rule => rule.Role).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
        var timeout = matching.Where(rule => string.IsNullOrWhiteSpace(rule.Role) || rule.Role == role)
            .Select(rule => rule.Timeout ?? ApprovalTimeout).DefaultIfEmpty(ApprovalTimeout).Min();
        return (role, timeout);
    }

    /// <summary>
    /// One new model call needs a free reservation. The smallest hard cap wins.
    /// A cap that cannot be read rejects the call instead of allowing it.
    /// </summary>
    public bool HasMoneyLimit => _money.Count > 0;

    public bool HasTokenLimit => _tokens.Count > 0;

    public bool Declares(string agent, string profile) => _profiles.Contains(new DeclaredProfile(agent, profile));

    /// <summary>
    /// True once money (spent plus reserved) or model calls reach the warning share of their smallest limit.
    /// </summary>
    public bool ThresholdCrossed(ExecutionState state)
    {
        if (_warnAt is not { } share)
        {
            return false;
        }

        var committed = state.ModelCalls.Sum(call => call.ActualUsd ?? call.ReservedUsd ?? 0m);
        if (SmallestMoneyHardLimit is { } money && committed >= money * share)
        {
            return true;
        }

        if (SmallestTokenHardLimit is { } tokens && state.TokensCommitted() >= tokens * share)
        {
            return true;
        }

        var calls = _modelCalls.Where(rule => rule.HardLimit is not null).Select(rule => rule.HardLimit!.Value).DefaultIfEmpty(-1).Min();
        return calls >= 0 && state.ModelCalls.Count >= calls * share;
    }

    /// <summary>The smallest readable money limit, or null when there is no limit or one of them cannot be read.</summary>
    public decimal? SmallestMoneyHardLimit =>
        _money.Count == 0 || _money.Any(rule => rule.HardLimitUsd is null)
            ? null
            : _money.Min(rule => rule.HardLimitUsd!.Value);

    /// <summary>
    /// Checks a new reservation against the smallest money limit. <paramref name="committed"/> is what the execution
    /// has already spent or reserved, settled calls at their actual cost and open calls at their reservation.
    /// </summary>
    public ModelCallBudgetDecision ReserveMoney(decimal committed, decimal? request)
    {
        if (_money.Count == 0)
        {
            return ModelCallBudgetDecision.NoLimit;
        }

        if (request is null || _money.Any(rule => rule.HardLimitUsd is null))
        {
            return ModelCallBudgetDecision.Unevaluable;
        }

        var hard = _money.Min(rule => rule.HardLimitUsd!.Value);
        return committed + request.Value > hard
            ? ModelCallBudgetDecision.Exhausted
            : ModelCallBudgetDecision.Reserve;
    }

    public bool HasAssignmentSpendLimit(PrincipalId agent) => _assignmentSpend.ContainsKey(agent);

    /// <summary>The agent's readable cap, or null when absent or unreadable.</summary>
    public decimal? AssignmentSpendHardLimit(PrincipalId agent) => _assignmentSpend.GetValueOrDefault(agent);

    /// <summary>
    /// Checks the request against the agent's cap. <paramref name="committed"/> is the known cost
    /// or reservation for that agent on that assignment, or null when it cannot be determined.
    /// </summary>
    public ModelCallBudgetDecision ReserveAssignmentSpend(PrincipalId agent, decimal? committed, decimal? request)
    {
        if (!_assignmentSpend.TryGetValue(agent, out var hard))
        {
            return ModelCallBudgetDecision.NoLimit;
        }

        if (hard is null || request is null or < 0 || committed is null or < 0)
        {
            return ModelCallBudgetDecision.Unevaluable;
        }

        // Subtract the larger amount first to avoid overflowing the sum or rounding away a small request.
        var larger = Math.Max(committed.Value, request.Value);
        var smaller = Math.Min(committed.Value, request.Value);
        return smaller > hard.Value - larger
            ? ModelCallBudgetDecision.Exhausted
            : ModelCallBudgetDecision.Reserve;
    }

    /// <summary>The smallest readable token limit, or null when there is no limit or one of them cannot be read.</summary>
    public long? SmallestTokenHardLimit =>
        _tokens.Count == 0 || _tokens.Any(rule => rule.HardLimit is null)
            ? null
            : _tokens.Min(rule => rule.HardLimit!.Value);

    /// <summary>
    /// Checks a new token reservation against the smallest token limit. <paramref name="committed"/> is what the
    /// execution has already spent or reserved. A null <paramref name="request"/> cannot be checked.
    /// </summary>
    public ModelCallBudgetDecision ReserveTokens(long committed, long? request)
    {
        if (_tokens.Count == 0)
        {
            return ModelCallBudgetDecision.NoLimit;
        }

        if (request is null || _tokens.Any(rule => rule.HardLimit is null))
        {
            return ModelCallBudgetDecision.Unevaluable;
        }

        var hard = _tokens.Min(rule => rule.HardLimit!.Value);
        return (decimal)committed + request.Value > hard
            ? ModelCallBudgetDecision.Exhausted
            : ModelCallBudgetDecision.Reserve;
    }

    /// <summary>Checks <paramref name="calls"/> more model calls against the smallest model-call limit.</summary>
    public ModelCallBudgetDecision ReserveModelCall(int alreadyRecorded, int calls = 1)
    {
        if (_modelCalls.Count == 0)
        {
            return ModelCallBudgetDecision.NoLimit;
        }

        if (_modelCalls.Any(rule => rule.HardLimit is null))
        {
            return ModelCallBudgetDecision.Unevaluable;
        }

        var hard = _modelCalls.Min(rule => rule.HardLimit!.Value);
        return (long)alreadyRecorded + calls > hard
            ? ModelCallBudgetDecision.Exhausted
            : ModelCallBudgetDecision.Reserve;
    }
}

public interface IEventIdGenerator
{
    EventId Next();
}

public sealed class GuidEventIdGenerator : IEventIdGenerator
{
    public EventId Next() => new(Guid.NewGuid().ToString("n"));
}
