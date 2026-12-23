using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Fires an application's due timers as admitted commands (Runtime §11, ADR-0050). The timers are in the execution store, so a
/// host that was down fires what came due meanwhile. Every host fires a timer under the same key, so it has one effect however
/// many hosts fire it, or how often.
/// </summary>
public sealed class TimerService(
    AdmissionPipeline pipeline, ITimerStore timers, TenantId tenant, string applicationName, Principal issuer, PackageRef? package = null)
{
    public const int BatchSize = 100;

    private readonly CommandSender _sender = new(pipeline);

    /// <summary>Fires the timers that are due now, up to <see cref="BatchSize"/> of them, and returns how many fired.</summary>
    public async Task<int> FireDueAsync(CancellationToken cancellationToken = default)
    {
        var fired = 0;
        foreach (var due in await timers.DueTimersAsync(tenant, applicationName, pipeline.Clock.GetUtcNow(), BatchSize, cancellationToken).ConfigureAwait(false))
        {
            var state = await pipeline.FindExecutionAsync(due.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                continue;
            }

            // The service has no correlation of its own: the timer belongs to the work its execution was started for.
            var started = (await pipeline.ExecutionEventsAsync(due.ExecutionId, cancellationToken: cancellationToken).ConfigureAwait(false))[0];
            var result = await _sender.SendAsync(Fire(tenant, issuer, due.ExecutionId, started.CorrelationId, due.Timer.Name, state.Revision), cancellationToken).ConfigureAwait(false);
            fired += result is { Accepted: true, Duplicate: false } ? 1 : 0;
        }

        if (timers is IApprovalRecoveryStore approvals)
        {
            foreach (var pending in await approvals.PendingApprovalResolutionsAsync(tenant, applicationName, package, BatchSize, cancellationToken).ConfigureAwait(false))
                await pipeline.RecoverApprovalResolutionAsync(tenant, pending, cancellationToken).ConfigureAwait(false);
        }

        return fired;
    }

    internal static CommandEnvelope Fire(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, string timerName, long revision) =>
        Command("fire-timer", CommandTypes.FireTimer, tenant, issuer, executionId, correlationId, timerName, revision, new FireTimerPayload(timerName));

    internal static CommandEnvelope Set(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, DurableTimer timer, long revision) =>
        Command("set-timer", CommandTypes.SetTimer, tenant, issuer, executionId, correlationId, timer.Name, revision, new SetTimerPayload(timer.Name, timer.Purpose, timer.DueAt));

    private static CommandEnvelope Command(
        string action, string type, TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, string timerName, long revision, CommandPayload payload) => new(
        new CommandId($"{action}-{timerName}-execution-{executionId.Value}"),
        $"{action}:{executionId.Value}:{timerName}",
        type,
        TypeVersion: 1,
        new SubjectRef(SubjectKinds.Execution, executionId.Value),
        revision,
        issuer,
        tenant,
        executionId,
        correlationId,
        null,
        payload);
}
