using AgentOS.Abstractions;

namespace AgentOS.Kernel.State;

/// <summary>One immutable output of a work item, recorded with the offering that produced it.</summary>
public sealed record PublishedArtifact(string WorkItemName, string ArtifactType, string OfferingId, string Content);

/// <summary>
/// A model call for one work item. <see cref="Content"/> is null until the response is recorded.
/// Recovery reuses a recorded response and does not send the call again (ADR-0014).
/// <see cref="FailedAttempts"/> counts attempts that failed, durably, so a call that keeps failing
/// ends its execution instead of being retried on every resume; <see cref="LastFailure"/> says why.
/// </summary>
public sealed record ModelCallJournal(
    string WorkItemName, string OfferingId, string IdempotencyKey, string? Content, int FailedAttempts = 0, string? LastFailure = null,
    decimal? ReservedUsd = null, decimal? ActualUsd = null);

/// <summary>
/// One step of a work item. <see cref="Outcome"/> is null while the step is open.
/// A replacement instance continues this step instead of starting another (ADR-0014).
/// </summary>
public sealed record StepJournal(string WorkItemName, int Number, string? Outcome);

/// <summary>
/// Authoritative condition of one execution. <see cref="Revision"/> is the sequence number of
/// the latest event in this execution's stream, so a command's expected revision and the event
/// order cannot drift apart (ADR-0003). <see cref="Input"/> is what the execution was started
/// with (Domain Model §12.1); it never changes. <see cref="BudgetThresholdReached"/> is set once, when spend
/// crosses the soft threshold.
/// </summary>
public sealed record ExecutionState(
    ExecutionId Id,
    TenantId Tenant,
    string ApplicationName,
    ExecutionPhase Phase,
    long Revision,
    IReadOnlyList<PublishedArtifact> Artifacts,
    IReadOnlyList<ModelCallJournal> ModelCalls,
    IReadOnlyList<StepJournal> Steps,
    string Input,
    bool BudgetThresholdReached = false,
    IReadOnlyList<AgentProfileSelection>? Profiles = null)
{
    /// <summary>The profile <paramref name="agent"/> was switched to, or null for its default.</summary>
    public string? ProfileOf(string agent) => Profiles?.FirstOrDefault(p => p.Agent == agent)?.Profile;
}

/// <summary>An agent's profile for the rest of one execution.</summary>
public sealed record AgentProfileSelection(string Agent, string Profile);

/// <summary>
/// Completed, Failed and Cancelled are terminal (Domain Model §12.1): no later command changes
/// the phase, the journals or the artifacts.
/// </summary>
public enum ExecutionPhase
{
    Running,
    Cancelled,
    Completed,
    Failed,
}

public static class ExecutionPhases
{
    public static bool IsTerminal(this ExecutionPhase phase) => phase != ExecutionPhase.Running;
}
