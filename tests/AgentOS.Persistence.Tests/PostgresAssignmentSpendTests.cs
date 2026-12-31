using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>An agent's spend limit in a run on PostgreSQL. Every reopening is a new store, so a run that continues reads everything from the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresAssignmentSpendTests : AssignmentSpendScenarios, IAsyncLifetime
{
    private readonly List<PostgresExecutionStore> _opened = [];

    public Task InitializeAsync() => PostgresExecutionStore.RecreateSchemaAsync(PostgresCollection.ConnectionString);

    public Task DisposeAsync()
    {
        _opened.ForEach(store => store.Dispose());
        return Task.CompletedTask;
    }

    /// <summary>The in-memory store is stopped before every commit. A few of them are enough to see that this one gives back the same state.</summary>
    protected override int StopsAtEvery => 4;

    protected override IExecutionStore Reopen()
    {
        lock (_opened)
        {
            // Two hosts that run at once use up to four stores. Older ones are done, and the database allows a limited number of connections.
            while (_opened.Count > 5)
            {
                _opened[0].Dispose();
                _opened.RemoveAt(0);
            }

            var store = new PostgresExecutionStore(PostgresCollection.ConnectionString);
            _opened.Add(store);
            return store;
        }
    }
}
