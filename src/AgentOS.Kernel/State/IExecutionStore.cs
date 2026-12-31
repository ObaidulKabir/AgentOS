using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;

namespace AgentOS.Kernel.State;

/// <summary>
/// The port the kernel commits through (ADR-0017). One commit writes the new state, its event
/// and the idempotency record together, or it writes nothing. The epoch is the lease fencing
/// token (ADR-0003): a commit that captured an older epoch is rejected. Implementations must be
/// safe to call concurrently; the commit is the only place state changes.
/// </summary>
public interface IExecutionStore
{
    Task<long> GetEpochAsync(CancellationToken cancellationToken = default);

    Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default);

    Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>Events of one execution with a sequence above <paramref name="afterSequence"/>, in order.</summary>
    Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default);

    Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// The port a timer service finds due timers through (ADR-0017). It only reads: a timer fires by an admitted
/// <see cref="CommandTypes.FireTimer"/>, which checks it again.
/// </summary>
/// <summary>Finds the executions whose external delegations the host still has to send or follow (ADR-0055).</summary>
public interface IExternalDelegationStore
{
    /// <summary>
    /// Running executions of one application in one tenant with an external delegation that is Requested, Sending or Running,
    /// at most <paramref name="limit"/> of them.
    /// </summary>
    Task<IReadOnlyList<ExecutionId>> ExecutionsWithExternalWorkAsync(TenantId tenant, string applicationName, int limit, CancellationToken cancellationToken = default);
}

public interface ITimerStore
{
    /// <summary>
    /// Timers still set on running executions of one application in one tenant that are due at <paramref name="now"/>, earliest first.
    /// </summary>
    Task<IReadOnlyList<DueTimer>> DueTimersAsync(
        TenantId tenant, string applicationName, DateTimeOffset now, int limit, CancellationToken cancellationToken = default);
}

/// <summary>Delivery of resolved human waits to the host. Acknowledging delivery never changes execution state.</summary>
public interface IQuestionResumeStore
{
    Task<IReadOnlyList<QuestionResume>> PendingQuestionResumesAsync(
        TenantId tenant, string applicationName, PackageRef? package, string? afterExecutionId, int limit,
        CancellationToken cancellationToken = default);

    Task AcknowledgeQuestionResumeAsync(ExecutionId execution, long throughRevision, CancellationToken cancellationToken = default);
}

public sealed record QuestionResume(
    ExecutionId ExecutionId, long Revision, string Input, Principal Issuer, string StartKey, string CommandId, CorrelationId CorrelationId);

public interface IApprovalRecoveryStore
{
    Task<IReadOnlyList<PendingApprovalResolution>> PendingApprovalResolutionsAsync(
        TenantId tenant, string applicationName, PackageRef? package, int limit, CancellationToken cancellationToken = default);
}

/// <summary>When a commit ends a person's wait for an approval, so that the waiting step must run again (ADR-0056, ADR-0064, point 7).</summary>
public static class ApprovalWakeup
{
    /// <summary>
    /// True when a deadline passed, or a decided command was carried out or refused. False when it only went on to wait for a second approval.
    /// </summary>
    public static bool IsDue(CommitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request is EndTimerCommit { Expiry: not null }
            || (request.Idempotency.Key.StartsWith(ApprovalRequest.ResolutionKeyPrefix, StringComparison.Ordinal)
                && request.Idempotency.RejectionCode != "approval-required");
    }
}

public sealed record PendingApprovalResolution(ExecutionId ExecutionId, string ApprovalId);

public sealed record DueTimer(ExecutionId ExecutionId, DurableTimer Timer);

/// <summary>
/// Remembered outcome of a command. A later command with the same tenant and key returns this
/// instead of taking effect again (Domain Model §12.4). <see cref="ExecutionId"/> is the execution
/// the original command named, so a replay that names another id still returns that execution
/// (or its rejection) and never invents a new one.
/// </summary>
public sealed record IdempotencyRecord(
    TenantId Tenant,
    string Key,
    bool Accepted,
    AdmissionStage DecidingStage,
    string Rule,
    string? RejectionCode,
    string Message,
    ExecutionId ExecutionId);

public enum CommitOutcomeKind
{
    Committed,
    StaleEpoch,
    Duplicate,
    Conflict,
}

public sealed record CommitOutcome(CommitOutcomeKind Kind, IdempotencyRecord? Record, ExecutionState? State);

/// <summary>An event whose sequence number the store assigns inside the commit, so streams stay gap-free.</summary>
public sealed record PendingEvent(
    EventId Id,
    string Type,
    int TypeVersion,
    SubjectRef Subject,
    Principal Actor,
    CorrelationId CorrelationId,
    string CausationId,
    string PayloadJson,
    DateTimeOffset OccurredAt);

public abstract record CommitRequest(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event);

public sealed record CreateExecutionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    string ApplicationName,
    string Input,
    PackageRef? Package = null,
    OutcomeDeclaration? Outcome = null) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record BeginModelCallCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    ModelCallJournal Call) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record CompleteModelCallCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string WorkItemName,
    string OfferingId,
    string Content,
    decimal? ActualUsd = null,
    IReadOnlyList<ModelToolRequest>? ToolRequests = null,
    long? ActualTokens = null) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record RecordModelCallFailureCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string WorkItemName,
    int FailedAttempts,
    string LastFailure) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record InvokeCapabilityCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    CapabilityCallJournal Call) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Marks an admitted call as being sent. It fits only a call whose mark is still false (ADR-0064, point 3).</summary>
public sealed record BeginCapabilityInvocationCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string WorkItemName,
    string IdempotencyKey) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record CompleteCapabilityInvocationCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string WorkItemName,
    string Capability,
    string IdempotencyKey,
    int Status,
    string Body) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record DefineSpaceCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    SpaceDefinition Space) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>The store numbers the interaction within its space, under the same lock that checks the revision.</summary>
public sealed record PostInteractionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    Interaction Interaction) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records an admitted split: its items join the execution's work (ADR-0043).</summary>
public sealed record ProposeSplitCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    IReadOnlyList<SplitWorkItem> Items) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records an admitted repair of a rejected outcome: its work item joins the execution's work (ADR-0063).</summary>
public sealed record ProposeRepairCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    RepairWorkItem Repair) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records a proposed delegation (ADR-0051, rule 5): the link is journaled, and the work item stays with its delegator until acceptance.</summary>
public sealed record DelegateCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    DelegationLink Link) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records an admitted hand-over to an external agent and its reservation, before anything is sent (ADR-0055).</summary>
public sealed record DelegateExternalCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    ExternalDelegation Delegation) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Replaces the external delegation at <paramref name="Index"/> with <paramref name="Delegation"/>, its next state (ADR-0055).</summary>
public sealed record RecordExternalDelegationCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    int Index,
    ExternalDelegation Delegation) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records a question an agent asked (ADR-0056, decision 9). Its id is unique in the execution.</summary>
public sealed record AskQuestionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    Question Question,
    DurableTimer Deadline) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records the first answer to an open question (ADR-0056, decision 10). A question already answered conflicts.</summary>
public sealed record AnswerQuestionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string QuestionId,
    string Answer,
    string Answerer) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Parks a command awaiting a person's approval (ADR-0056, decision 1). Nothing in the command takes effect.</summary>
public sealed record ParkApprovalCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    ApprovalRequest Approval,
    DurableTimer Deadline) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records the first decision on a pending approval (ADR-0056, decision 3). A second decision conflicts.</summary>
public sealed record DecideApprovalCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string ApprovalId,
    ApprovalStatus Status,
    string Decider,
    string? Reason,
    bool Used) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records an acceptance (ADR-0051, rule 5): the proposed link takes effect and the open step passes to the delegatee.</summary>
public sealed record AcceptDelegationCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string WorkItemName,
    string Delegatee) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records a failed integrity read (ADR-0041). Only the event is appended; the revision advances and nothing else changes.</summary>
public sealed record RecordArtifactIntegrityFailureCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records a gate's verdict on one draft (ADR-0044).</summary>
public sealed record RecordGateVerdictCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    GateVerdict Verdict) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records the outcome contract's verdict on one version of the outcome (ADR-0063).</summary>
public sealed record RecordOutcomeVerdictCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    OutcomeVerdict Verdict) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record RecordQualityVerdictCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    QualityVerdict Verdict) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record BeginStepCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    StepJournal Step) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record CompleteStepCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string WorkItemName,
    string Outcome) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record PublishArtifactCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    PublishedArtifact Artifact) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record SetTimerCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    DurableTimer Timer) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>
/// Moves a set timer to <paramref name="Status"/>. <paramref name="Ending"/> is what firing it does to the execution, if anything:
/// its event takes the next sequence number in the same commit, so a fired deadline and its failed execution are never apart.
/// </summary>
public sealed record EndTimerCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    string TimerName,
    TimerStatus Status,
    ExecutionEnding? Ending = null,
    CapabilityCallJournal? TimeoutResult = null,
    ApprovalExpiry? Expiry = null) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record ExecutionEnding(ExecutionPhase Phase, PendingEvent Event);

public sealed record ApprovalExpiry(string ApprovalId, IdempotencyRecord Refusal, PendingEvent Event);

public sealed record ApplyTransitionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    ExecutionPhase Phase,
    long ExpectedRevision) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>
/// Records a rejection. The event is appended to the execution only when
/// <see cref="AppendToExecutionIfPresent"/> is set and the execution already belongs to this
/// tenant. Unauthorized and malformed commands stay in the tenant log so they cannot advance
/// an execution's revision. When <see cref="ExpectedRevision"/> is supplied, a stale decision
/// writes nothing and must be retried.
/// </summary>
public sealed record RecordRejectionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    bool AppendToExecutionIfPresent,
    long? ExpectedRevision = null) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record BudgetThresholdCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

public sealed record SwitchAgentProfileCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    AgentProfileSelection Selection) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>A null <paramref name="Allocation"/> records only the event: nothing was feasible.</summary>
public sealed record AllocationCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    WorkAllocation? Allocation) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

/// <summary>Records an admitted request to run a declared command and, when it came from a model's tool call, journals that call as unanswered (ADR-0058).</summary>
public sealed record RunCommandCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    long ExpectedRevision,
    CapabilityCallJournal? Call = null) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);
