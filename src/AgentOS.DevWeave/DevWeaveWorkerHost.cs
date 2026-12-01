using DevWeave.AgentClient;

namespace AgentOS.DevWeave;

/// <summary>
/// Keeps an AgentOS runtime taking ready work from DevWeave: drain what is ready, wait, ask again, until stopped.
/// Run one per agent credential; several hosts on different credentials share the backlog without taking the same item.
/// </summary>
public sealed class DevWeaveWorkerHost
{
    private readonly WorkerLoop _loop;
    private readonly TimeSpan _pollInterval;

    public DevWeaveWorkerHost(WorkerLoop loop, TimeSpan pollInterval)
    {
        _loop = loop ?? throw new ArgumentNullException(nameof(loop));
        _pollInterval = pollInterval > TimeSpan.Zero
            ? pollInterval
            : throw new ArgumentOutOfRangeException(nameof(pollInterval), "The poll interval must be positive.");
    }

    /// <summary>Runs until <paramref name="ct"/> is cancelled. Each round's results are passed to <paramref name="onRound"/>.</summary>
    public async Task RunAsync(Action<IReadOnlyList<RunResult>>? onRound = null, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var results = await _loop.RunUntilIdleAsync(ct: ct).ConfigureAwait(false);
            if (results.Count > 0)
            {
                onRound?.Invoke(results);
            }

            try
            {
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
