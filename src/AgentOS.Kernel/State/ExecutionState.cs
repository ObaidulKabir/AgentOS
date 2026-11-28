using AgentOS.Abstractions;

namespace AgentOS.Kernel.State;

/// <summary>
/// Authoritative condition of one execution. <see cref="Revision"/> is the sequence number of
/// the latest event in this execution's stream, so a command's expected revision and the event
/// order cannot drift apart (ADR-0003).
/// </summary>
/// <summary>One immutable output of a work item, recorded with the offering that produced it.</summary>
public sealed record PublishedArtifact(string WorkItemName, string ArtifactType, string OfferingId, string Content);

public sealed record ExecutionState(
    ExecutionId Id,
    TenantId Tenant,
    string ApplicationName,
    ExecutionPhase Phase,
    long Revision,
    IReadOnlyList<PublishedArtifact> Artifacts);

public enum ExecutionPhase
{
    Running,
    Cancelled,
}
