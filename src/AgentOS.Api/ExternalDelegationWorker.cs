using AgentOS.Runtime.Services;

namespace AgentOS.Api;

/// <summary>
/// Sends the hosted application's admitted external delegations and follows their tasks while the host runs (ADR-0055), starting
/// with what was left open when it last stopped. The poll timers it sets are fired by <see cref="TimerWorker"/>.
/// </summary>
public sealed class ExternalDelegationWorker(ExternalDelegationFollower follower, ILogger<ExternalDelegationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await follower.AdvanceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Every delegation's state is in the store, so the next pass carries on from it. The key is never in a message here.
                logger.LogError(ex, "External delegations could not be advanced; trying again.");
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
