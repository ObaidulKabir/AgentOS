using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;

namespace AgentOS.Agent;

/// <summary>
/// Submits commands for work that runs concurrently on one execution. A command that loses a
/// revision race wrote nothing, so it is re-sent at the current revision with the same key.
/// That is safe because admission re-checks every work-item rule (step, call, artifact, budget)
/// on each attempt. A conflict means another command committed, so retries always make progress.
/// </summary>
public sealed class CommandSender
{
    public const int MaxAttempts = 100;

    private readonly AdmissionPipeline _pipeline;

    public CommandSender(AdmissionPipeline pipeline)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
    }

    public async Task<AdmissionResult> SendAsync(CommandEnvelope command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        for (var attempt = 1; ; attempt++)
        {
            var result = await _pipeline.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
            if (!result.IsRetryableConflict
                || command.ExpectedRevision is null
                || result.State is null
                || attempt >= MaxAttempts)
            {
                return result;
            }

            command = command with { ExpectedRevision = result.State.Revision };
        }
    }
}
