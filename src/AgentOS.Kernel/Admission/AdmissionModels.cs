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
/// which may have moved on since the original decision.
/// </summary>
public sealed record AdmissionResult(
    bool Accepted,
    bool Duplicate,
    AdmissionStage DecidingStage,
    string Rule,
    string? RejectionCode,
    string Message,
    ExecutionState? State,
    IReadOnlyList<StageTrace> Trace);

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
public sealed record AutonomyConstraint(PrincipalId Agent, string ActionKey, AutonomyVerdict Verdict);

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

    public AdmissionCatalog(
        IEnumerable<PrincipalId> knownPrincipals,
        IEnumerable<Grant> grants,
        IEnumerable<AutonomyConstraint>? autonomy = null)
    {
        ArgumentNullException.ThrowIfNull(knownPrincipals);
        ArgumentNullException.ThrowIfNull(grants);
        _known = knownPrincipals.ToHashSet();
        _grants = grants.ToHashSet();
        _autonomy = autonomy?.ToList() ?? [];
    }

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
}

public interface IEventIdGenerator
{
    EventId Next();
}

public sealed class GuidEventIdGenerator : IEventIdGenerator
{
    public EventId Next() => new(Guid.NewGuid().ToString("n"));
}
