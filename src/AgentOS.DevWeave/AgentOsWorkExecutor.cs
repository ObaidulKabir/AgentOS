using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Runtime.Services;
using DevWeave.AgentClient;

namespace AgentOS.DevWeave;

/// <summary>
/// The AgentOS application, assignee and model offering every DevWeave work item runs under. One fixed mapping keeps the
/// first pilot simple; the executor takes it through this record so it can later vary by work item.
/// </summary>
public sealed record DevWeaveWorkMapping(string ApplicationName, string Assignee, string ArtifactType, string PinnedOfferingId);

/// <summary>
/// Runs a work item that DevWeave handed out through AgentOS's <see cref="LocalWorkRunner"/>.
/// The execution id is derived from the DevWeave work item, so a retry after a crash or a take-over resumes the same
/// execution: the journaled model call is reused and the model is not called twice (ADR-0014).
/// </summary>
public sealed class AgentOsWorkExecutor : IWorkExecutor
{
    private readonly LocalWorkRunner _runner;
    private readonly TenantId _tenant;
    private readonly Principal _issuer;
    private readonly DevWeaveWorkMapping _mapping;

    public AgentOsWorkExecutor(LocalWorkRunner runner, TenantId tenant, Principal issuer, DevWeaveWorkMapping mapping)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _tenant = tenant;
        _issuer = issuer ?? throw new ArgumentNullException(nameof(issuer));
        _mapping = mapping ?? throw new ArgumentNullException(nameof(mapping));
    }

    public static ExecutionId ExecutionFor(ClaimedWork work) => new("devweave-" + work.Id.ToString("N"));

    public async Task<WorkOutcome> ExecuteAsync(ClaimedWork work, WorkProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(progress);

        // The title says what to do; the description carries the detail and the acceptance checks as the input.
        var step = new WorkStep(
            _mapping.ApplicationName,
            work.Key,
            _mapping.Assignee,
            work.Title,
            string.IsNullOrWhiteSpace(work.Description) ? work.Title : work.Description,
            _mapping.ArtifactType,
            _mapping.PinnedOfferingId);

        progress.Note = $"AgentOS is running {work.Key}.";
        var result = await _runner.RunAsync(
            _tenant, _issuer, ExecutionFor(work), new CorrelationId("devweave-" + work.Key), step, ct).ConfigureAwait(false);

        if (result.Completed)
        {
            return WorkOutcome.Completed(
                $"AgentOS published its artifact for {work.Key} with offering {result.Inference?.OfferingId ?? "unknown"}.");
        }

        // Governance refused the work, so it cannot succeed as it stands: say so instead of retrying it forever.
        if (result.Rejection is { IsGovernanceRejection: true } rejection)
        {
            return WorkOutcome.Failed(
                $"AgentOS refused {work.Key} at {rejection.DecidingStage} ({rejection.Rule}): {rejection.Message}");
        }

        // The model call used up its failed attempts, so handing it to another agent would only fail again.
        if (result.ModelCallGaveUp)
        {
            return WorkOutcome.Failed($"AgentOS gave up on {work.Key}: {result.Failure}");
        }

        // Anything else, such as a model call that did not return this time, may work next time: give it back for another try.
        return WorkOutcome.GiveBack(result.Failure ?? $"AgentOS could not finish {work.Key}.");
    }
}
