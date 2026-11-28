namespace AgentOS.Abstractions;

/// <summary>
/// Something that happened, appended in one transaction with the state it describes (ADR-0003).
/// Sequence numbers are gap-free inside a single execution stream. A rejection that must not
/// touch that stream uses the same shape and lives in the tenant rejection log instead.
/// </summary>
public sealed record EventEnvelope(
    EventId Id,
    string Type,
    int TypeVersion,
    SubjectRef Subject,
    TenantId Tenant,
    ExecutionId ExecutionId,
    long Sequence,
    DateTimeOffset OccurredAt,
    Principal Actor,
    CorrelationId CorrelationId,
    string CausationId,
    string PayloadJson);
