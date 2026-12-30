using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>The rules for one tool on PostgreSQL. Every reopening is a new store, so nothing is remembered outside the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresToolRuleTests : ToolRuleScenarios, IAsyncLifetime
{
    private readonly List<PostgresExecutionStore> _opened = [];

    public Task InitializeAsync() => PostgresExecutionStore.RecreateSchemaAsync(PostgresCollection.ConnectionString);

    public Task DisposeAsync()
    {
        _opened.ForEach(store => store.Dispose());
        return Task.CompletedTask;
    }

    protected override IExecutionStore Reopen()
    {
        var store = new PostgresExecutionStore(PostgresCollection.ConnectionString);
        _opened.Add(store);
        return store;
    }
}
