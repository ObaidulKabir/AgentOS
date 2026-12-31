using AgentOS.Abstractions;
using AgentOS.Kernel.State;

namespace AgentOS.Tests;

internal sealed class HostStoppedException : Exception;

/// <summary>A store whose host is gone just before one of its commits.</summary>
internal sealed class StoppingStore(IExecutionStore inner, Func<CommitRequest, bool> stopsBefore) : IExecutionStore
{
    public Task<long> GetEpochAsync(CancellationToken cancellationToken = default) => inner.GetEpochAsync(cancellationToken);

    public Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) => inner.FindExecutionAsync(id, cancellationToken);

    public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default) =>
        inner.FindIdempotencyAsync(tenant, idempotencyKey, cancellationToken);

    public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
        inner.ExecutionEventsAsync(id, afterSequence, cancellationToken);

    public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
        inner.TenantRejectionsAsync(tenant, cancellationToken);

    public Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default) =>
        stopsBefore(request) ? throw new HostStoppedException() : inner.CommitAsync(expectedEpoch, request, cancellationToken);
}
