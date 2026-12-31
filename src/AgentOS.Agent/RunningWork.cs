using AgentOS.Kernel.State;

namespace AgentOS.Agent;

/// <summary>
/// The work items one run is working on. A call that does not fit the application's money limit asks here whether a call of
/// another item may still give some back (ADR-0069). An item that has ended gives nothing back, and neither does one that waits itself.
/// </summary>
public sealed class RunningWork(IEnumerable<string> workItems)
{
    private readonly object _gate = new();
    private readonly HashSet<string> _working = new(workItems, StringComparer.Ordinal);

    /// <summary>The run is done with a work item, whatever came of it.</summary>
    public void Ended(string workItemName)
    {
        lock (_gate)
        {
            _working.Remove(PlannedItemOf(workItemName));
        }
    }

    /// <summary>The planned items that this run works on now, without those that wait for money.</summary>
    internal IReadOnlySet<string> Now()
    {
        lock (_gate)
        {
            return _working.ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Whether one of <paramref name="working"/> holds money with an open call. That may be a call that a stopped host left open and that
    /// this run has yet to resume.
    /// </summary>
    internal static bool MayFreeMoney(ExecutionState state, IReadOnlySet<string> working) =>
        state.ModelCalls.Any(call => call.Content is null && working.Contains(PlannedItemOf(call.WorkItemName)));

    /// <summary>While an item waits, no other item waits for it. Dispose the result when it goes on.</summary>
    internal IDisposable Waiting(string workItemName)
    {
        var item = PlannedItemOf(workItemName);
        lock (_gate)
        {
            _working.Remove(item);
        }

        return new Wait(this, item);
    }

    /// <summary>A judge's call is named after the item it judges, and a split item after its parent.</summary>
    private static string PlannedItemOf(string name) => name.Split('/', '#')[0];

    private sealed class Wait(RunningWork running, string item) : IDisposable
    {
        public void Dispose()
        {
            lock (running._gate)
            {
                running._working.Add(item);
            }
        }
    }
}
