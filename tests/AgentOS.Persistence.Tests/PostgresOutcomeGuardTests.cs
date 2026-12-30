using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>The outcome guard on PostgreSQL. Every reopening is a new store, so nothing is remembered outside the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresOutcomeGuardTests : OutcomeGuardScenarios, IAsyncLifetime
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
    public async Task AnExecutionStartedBeforeOutcomesWereRecordedIsNotEvaluatedAndCompletes()
    {
        var tenant = new TenantId("acme");
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var execution = new ExecutionId("exec-before-0033");
        var catalog = new AdmissionCatalog(
            [host.Id], [new Grant(tenant, host.Id, AdmissionActions.StartExecution), new Grant(tenant, host.Id, AdmissionActions.CompleteExecution)]);
        CommandEnvelope Command(string type, long? revision, CommandPayload payload) =>
            new(new CommandId("cmd-" + type), type, type, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), revision, host, tenant, execution,
                new CorrelationId("corr-1"), null, payload);
        Assert.True((await new AdmissionPipeline(Reopen(), catalog).SubmitAsync(
            Command(CommandTypes.StartExecution, null, new StartExecutionPayload("Research", "Is it safe?")))).Accepted);

        // The database goes back to what it was before the migration.
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(PostgresCollection.ConnectionString))
        await using (var drop = dataSource.CreateCommand(
            "drop table kernel.outcome_verdict; alter table kernel.execution drop column outcome_name, drop column outcome_work_item, drop column outcome_contract"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(PostgresCollection.ConnectionString);
        await using (var check = Npgsql.NpgsqlDataSource.Create(PostgresCollection.ConnectionString))
        await using (var results = check.CreateCommand(
            "select count(*) from information_schema.columns where table_schema = 'kernel' and table_name = 'outcome_verdict' and column_name = 'results'"))
        {
            Assert.Equal(1L, await results.ExecuteScalarAsync());
        }

        var state = (await upgraded.FindExecutionAsync(execution))!;
        Assert.Null(state.Outcome);
        Assert.Equal(OutcomeAcceptance.NotEvaluated, state.Acceptance);
        var completed = await new AdmissionPipeline(upgraded, catalog).SubmitAsync(
            Command(CommandTypes.CompleteExecution, state.Revision, new CompleteExecutionPayload()));
        Assert.True(completed.Accepted, completed.Message);
        Assert.Equal(ExecutionPhase.Completed, completed.State!.Phase);
    }
}
