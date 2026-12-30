using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>Judging the outcome on PostgreSQL. Every reopening is a new store, so a run that continues reads everything from the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresOutcomeJudgeTests : OutcomeJudgeScenarios, IAsyncLifetime
{
    private readonly List<PostgresExecutionStore> _opened = [];

    public Task InitializeAsync() => PostgresExecutionStore.RecreateSchemaAsync(PostgresCollection.ConnectionString);

    public Task DisposeAsync()
    {
        _opened.ForEach(store => store.Dispose());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnOutcomeChangedInTheDatabaseIsNeverJudgedOrAccepted()
    {
        await StopBeforeTheOutcomeIsJudged();
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(PostgresCollection.ConnectionString))
        await using (var change = dataSource.CreateCommand("update kernel.artifact set content = 'Enter the EU market now.' where work_item_name = 'compose'"))
        {
            Assert.Equal(1, await change.ExecuteNonQueryAsync());
        }

        var (result, state) = await ContinueWithWillingJudges();

        Assert.False(result.Completed);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.NotEvaluated), (state.Phase, state.Acceptance));
        Assert.Empty(state.OutcomeVerdicts ?? []);
        Assert.Contains("hash", result.Failure, StringComparison.OrdinalIgnoreCase);
    }

    protected override IExecutionStore Reopen()
    {
        var store = new PostgresExecutionStore(PostgresCollection.ConnectionString);
        _opened.Add(store);
        return store;
    }
}
