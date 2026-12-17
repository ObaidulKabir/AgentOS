using AgentOS.Abstractions;
using AgentOS.Kernel.State;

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
        !Accepted && DecidingStage is AdmissionStage.Authentication or AdmissionStage.Permission
            or AdmissionStage.Autonomy or AdmissionStage.Policy or AdmissionStage.Budget;
}

/// <summary>
/// Who may issue which action in which tenant. Grants are not inferred from being a known
/// principal. Agent-origin commands are also checked against <see cref="AutonomyConstraint"/>
/// rules. Policy and budget are still deferred.
/// </summary>
public sealed record Grant(TenantId Tenant, PrincipalId Principal, string Action);

/// <summary>
/// One unconditional autonomy rule for an agent. An allow that depends on a <c>where</c>
/// expression is not represented here: the host must not install an allow it cannot evaluate.
/// A deny is installed even when it has a condition, because dropping it would widen the boundary.
/// </summary>
/// <summary>
/// One autonomy rule for an agent. <see cref="Limit"/> is a bound the rule carries, such as the depth in
/// <c>allow split depth &lt;= 1</c> (ADR-0043); a rule without one means what it always meant.
/// </summary>
public sealed record AutonomyConstraint(PrincipalId Agent, string ActionKey, AutonomyVerdict Verdict, int? Limit = null);

/// <summary>How large splits may grow (ADR-0043 decision 10). Catalog values, so a deployment can change them.</summary>
public sealed record SplitLimits(int MaxItemsPerSplit = 10, int MaxItemsPerExecution = 50)
{
    public static SplitLimits Default { get; } = new();
}

/// <summary>Built-in tools whose effect is itself an admitted command, so the runtime records their answers directly (ADR-0043).</summary>
public static class BuiltInTools
{
    public const string Split = "split";

    public static bool AnswersByRecord(string tool) => tool == Split;
}

/// <summary>
/// One unconditional application policy rule. Rules from every policy are combined and the
/// most restrictive wins: deny, then require-approval, then allow (Domain Model §11.5).
/// An action with no policy rule is allowed. An allow that depends on a <c>where</c> expression
/// is not installed, because that condition is not evaluated yet.
/// </summary>
public sealed record PolicyConstraint(string ActionKey, AutonomyVerdict Verdict);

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
    public const string CancelExecution = "execution.cancel";
    public const string PublishArtifact = "artifact.publish";
    public const string ModelCall = "model.call";
    public const string RecordStep = "step.record";
    public const string CompleteExecution = "execution.complete";
    public const string FailExecution = "execution.fail";
    public const string RecordBudget = "budget.record";
    public const string SwitchProfile = "agent.switch-profile";
    public const string Allocate = "resource.allocate";
    public const string CapabilityInvoke = "capability.invoke";
    public const string DefineSpace = "space.define";
    /// <summary>Splitting an agent's own work item (ADR-0037, ADR-0043).</summary>
    public const string WorkSplit = "work.split";
    /// <summary>Recording criterion results and gate verdicts: the quality engine's own action (ADR-0044).</summary>
    public const string QualityVerdict = "quality.verdict";
    /// <summary>The bare action for posting an interaction: a grant to post at all (ADR-0042).</summary>
    public const string Message = "coordination.message";

    /// <summary>The autonomy action for messaging one recipient. Autonomy is checked per recipient (ADR-0042).</summary>
    public static string MessageTo(string recipient) => Message + ":" + recipient;
}

/// <summary>The effect classes a capability may declare (AOL §4.3; ADR-0039).</summary>
public static class CapabilityEffects
{
    public static readonly IReadOnlyList<string> All =
        ["none", "read.internal", "read.external", "write.internal", "write.external"];
}

public enum AutonomyDecision
{
    Allow,
    Deny,
    RequireApproval,
    DefaultDeny,
}

public sealed class AdmissionCatalog
{
    private readonly HashSet<PrincipalId> _known;
    private readonly HashSet<Grant> _grants;
    private readonly List<AutonomyConstraint> _autonomy;
    private readonly List<PolicyConstraint> _policies;
    private readonly List<ModelCallBudgetRule> _modelCalls;
    private readonly List<MoneyBudgetRule> _money;
    private readonly decimal? _warnAt;
    private readonly HashSet<DeclaredProfile> _profiles;

    public AdmissionCatalog(
        IEnumerable<PrincipalId> knownPrincipals,
        IEnumerable<Grant> grants,
        IEnumerable<AutonomyConstraint>? autonomy = null,
        IEnumerable<PolicyConstraint>? policies = null,
        IEnumerable<ModelCallBudgetRule>? modelCalls = null,
        IEnumerable<MoneyBudgetRule>? money = null,
        decimal? warnAt = null,
        IEnumerable<DeclaredProfile>? profiles = null,
        SplitLimits? splits = null)
    {
        ArgumentNullException.ThrowIfNull(knownPrincipals);
        ArgumentNullException.ThrowIfNull(grants);
        _known = knownPrincipals.ToHashSet();
        _grants = grants.ToHashSet();
        _autonomy = autonomy?.ToList() ?? [];
        _policies = policies?.ToList() ?? [];
        _modelCalls = modelCalls?.ToList() ?? [];
        _money = money?.ToList() ?? [];
        _warnAt = warnAt;
        _profiles = profiles?.ToHashSet() ?? [];
        Splits = splits ?? SplitLimits.Default;
    }

    /// <summary>How large splits may grow in this deployment (ADR-0043).</summary>
    public SplitLimits Splits { get; }

    /// <summary>
    /// The deepest level an agent's splits may reach (ADR-0043 decision 4): 0 unless its autonomy allows <c>work.split</c>.
    /// When several allow rules carry a depth, the smallest wins (ADR-0005). An allow with no depth allows nothing.
    /// </summary>
    public int SplitDepthFor(PrincipalId agent) =>
        AutonomyFor(agent, AdmissionActions.WorkSplit) != AutonomyDecision.Allow
            ? 0
            : _autonomy.Where(rule => rule.Agent == agent && rule.ActionKey == AdmissionActions.WorkSplit && rule.Verdict == AutonomyVerdict.Allow)
                .Select(rule => rule.Limit ?? 0).DefaultIfEmpty(0).Min();

    public bool IsKnown(PrincipalId principal) => _known.Contains(principal);

    public bool HasGrant(TenantId tenant, PrincipalId principal, string action) =>
        _grants.Contains(new Grant(tenant, principal, action));

    /// <summary>Deny wins. An agent with no matching allow is denied.</summary>
    public AutonomyDecision AutonomyFor(PrincipalId agent, string actionKey)
    {
        var rules = _autonomy.Where(rule => rule.Agent == agent && rule.ActionKey == actionKey).ToArray();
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

    /// <summary>Deny wins over require-approval, which wins over allow. No rule allows the action.</summary>
    public PolicyDecision PolicyFor(string actionKey)
    {
        var rules = _policies.Where(rule => rule.ActionKey == actionKey).ToArray();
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

    /// <summary>
    /// One new model call needs a free reservation. The smallest hard cap wins.
    /// A cap that cannot be read rejects the call instead of allowing it.
    /// </summary>
    public bool HasMoneyLimit => _money.Count > 0;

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

    public ModelCallBudgetDecision ReserveModelCall(int alreadyRecorded)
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
        return alreadyRecorded + 1 > hard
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
