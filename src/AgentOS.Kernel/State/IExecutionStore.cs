using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;

namespace AgentOS.Kernel.State;

/// <summary>
/// The port the kernel commits through (ADR-0017). One commit writes the new state, its event
/// and the idempotency record together, or it writes nothing. <see cref="Epoch"/> is the lease
/// fencing token (ADR-0003): a commit that captured an older epoch is rejected.
/// </summary>
public interface IExecutionStore
{
    long Epoch { get; }

    ExecutionState? FindExecution(ExecutionId id);

    IdempotencyRecord? FindIdempotency(TenantId tenant, string idempotencyKey);

    IReadOnlyList<EventEnvelope> ExecutionEvents(ExecutionId id);

    IReadOnlyList<EventEnvelope> TenantRejections(TenantId tenant);

    CommitOutcome Commit(long expectedEpoch, CommitRequest request);
}

/// <summary>
/// Remembered outcome of a command. A later command with the same tenant and key returns this
/// instead of taking effect again (Domain Model §12.4).
/// </summary>
public sealed record IdempotencyRecord(
    TenantId Tenant,
    string Key,
    bool Accepted,
    AdmissionStage DecidingStage,
    string Rule,
    string? RejectionCode,
    string Message);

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
    string ApplicationName) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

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
    string Content) : CommitRequest(Tenant, ExecutionId, Idempotency, Event);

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
