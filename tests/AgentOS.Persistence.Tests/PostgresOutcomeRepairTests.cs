using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>The repair rules on PostgreSQL. Every reopening is a new store, so nothing is remembered outside the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresOutcomeRepairTests : OutcomeRepairScenarios, IAsyncLifetime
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

    [Fact]
    public async Task AnExecutionStartedBeforeRepairsWereRecordedKeepsItsOutcomeAndAllowsNone()
    {
        var tenant = new TenantId("acme");
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var execution = new ExecutionId("exec-before-0035");
        var outcome = new OutcomeDeclaration("report", "compose", "AnswersTheQuestion", MaxRepairs: 2);
        var catalog = new AdmissionCatalog([host.Id], [new Grant(tenant, host.Id, AdmissionActions.StartExecution)]);
        Assert.True((await new AdmissionPipeline(Reopen(), catalog).SubmitAsync(new CommandEnvelope(
            new CommandId("cmd-start"), "start", CommandTypes.StartExecution, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), null, host, tenant,
            execution, new CorrelationId("corr-1"), null, new StartExecutionPayload("Research", "Is it safe?", Outcome: outcome)))).Accepted);

        // The database goes back to what it was before the migration.
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(PostgresCollection.ConnectionString))
        await using (var drop = dataSource.CreateCommand("drop table kernel.repair_item; alter table kernel.execution drop column outcome_max_repairs"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(PostgresCollection.ConnectionString);

        var state = (await upgraded.FindExecutionAsync(execution))!;
        Assert.Equal(outcome with { MaxRepairs = 0 }, state.Outcome);
        Assert.Empty(state.Repairs!);
    }
}
