using AgentOS.Agent;
using AgentOS.Kernel.State;

namespace AgentOS.Api;

/// <summary>Recovers answered or timed-out questions, including those resolved before a host restart.</summary>
internal sealed class QuestionResumeWorker(
    IQuestionResumeStore questions, HostedApplication application, ExecutionWorker executions, ILogger<QuestionResumeWorker> logger) : BackgroundService
{
    private const int BatchSize = 64;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? after = null;
        using var poll = new PeriodicTimer(PollInterval);
        do
        {
            try
            {
                var deployment = application.Deployment;
                var batch = await questions.PendingQuestionResumesAsync(
                    deployment.Tenant, deployment.ApplicationName, application.Package, after, BatchSize, stoppingToken).ConfigureAwait(false);
                foreach (var ready in batch)
                {
                    executions.TryRun(new ExecutionRun(ready.ExecutionId, ready.CorrelationId, ready.Input,
                        new ExecutionStart(ready.Issuer, ready.StartKey, ready.CommandId)) { QuestionResumeRevision = ready.Revision });
                }

                // Advance even when an execution is already claimed, so it cannot hide later ones.
                after = batch.Count < BatchSize ? null : batch[^1].ExecutionId.Value;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Pending question results could not be scheduled; trying again.");
            }
        }
        while (await poll.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
