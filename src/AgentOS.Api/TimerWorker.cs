using AgentOS.Runtime.Services;

namespace AgentOS.Api;

/// <summary>
/// Fires the hosted application's due timers while the host runs, starting with those that came due while it was down. A run
/// watches its own deadline; this also covers executions that no run is working on.
/// </summary>
public sealed class TimerWorker(TimerService timers, ILogger<TimerWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // A full batch may have left more behind, so it is followed at once.
                if (await timers.FireDueAsync(stoppingToken).ConfigureAwait(false) < TimerService.BatchSize)
                {
                    await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The timers are still in the store, so the next pass tries them again.
                logger.LogError(ex, "Due timers could not be fired; trying again.");
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
