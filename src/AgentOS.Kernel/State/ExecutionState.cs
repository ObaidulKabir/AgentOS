using AgentOS.Abstractions;

namespace AgentOS.Kernel.State;

/// <summary>
/// Authoritative condition of one execution. <see cref="Revision"/> is the sequence number of
/// the latest event in this execution's stream, so a command's expected revision and the event
/// order cannot drift apart (ADR-0003).
/// </summary>
public sealed record ExecutionState(
    ExecutionId Id,
    TenantId Tenant,
    string ApplicationName,
    ExecutionPhase Phase,
    long Revision);

public enum ExecutionPhase
{
    Running,
    Cancelled,
}
