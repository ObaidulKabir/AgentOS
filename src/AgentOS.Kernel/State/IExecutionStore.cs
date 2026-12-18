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
    string Input) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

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
/// an execution's revision.
/// </summary>
public sealed record RecordRejectionCommit(
    TenantId Tenant,
    ExecutionId ExecutionId,
    IdempotencyRecord Idempotency,
    PendingEvent Event,
    bool AppendToExecutionIfPresent) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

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
