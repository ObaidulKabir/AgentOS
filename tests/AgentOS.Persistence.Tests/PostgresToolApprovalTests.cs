using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>Approving one tool call on PostgreSQL. Every reopening is a new store, so a run that continues reads everything from the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresToolApprovalTests : ToolApprovalScenarios, IAsyncLifetime
{
    private readonly List<PostgresExecutionStore> _opened = [];

    public Task InitializeAsync() => PostgresExecutionStore.RecreateSchemaAsync(PostgresCollection.ConnectionString);

    public Task DisposeAsync()
    {
        _opened.ForEach(store => store.Dispose());
        return Task.CompletedTask;
    }

    /// <summary>Several hosts work at once here, so a store stays open until the test ends.</summary>
    protected override IExecutionStore Reopen()
    {
        var store = new PostgresExecutionStore(PostgresCollection.ConnectionString);
        lock (_opened)
        {
            _opened.Add(store);
        }

        return store;
    }

    [Fact]
    public async Task ADatabaseFromBeforeArgumentsWereKeptOpensAndItsCallsHaveNone()
    {
        var tenant = new TenantId("acme");
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var execution = new ExecutionId("exec-before-0038");
        var catalog = new AdmissionCatalog(
            [host.Id], [new Grant(tenant, host.Id, AdmissionActions.StartExecution), new Grant(tenant, host.Id, AdmissionActions.CapabilityInvoke)]);
        CommandEnvelope Command(string key, string type, long? revision, CommandPayload payload) => new(
            new CommandId("cmd-" + key), key, type, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), revision, host, tenant, execution, new CorrelationId("corr"), null, payload);
        var started = await new AdmissionPipeline(Reopen(), catalog).SubmitAsync(Command("start", CommandTypes.StartExecution, null, new StartExecutionPayload("RefundDesk", "7")));
        var asked = await new AdmissionPipeline(Reopen(), catalog).SubmitAsync(
            Command("ask", CommandTypes.InvokeCapability, started.State!.Revision, new InvokeCapabilityPayload("refund", "FindOrder", "read.external", "tool:1:c1", """{"order":"7"}""")));
        Assert.True(asked.Accepted, asked.Message);

        // The database goes back to what it was before the migration.
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(PostgresCollection.ConnectionString))
        await using (var drop = dataSource.CreateCommand("alter table kernel.capability_call drop column arguments_json, drop column sending"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(PostgresCollection.ConnectionString);

        var call = (await upgraded.FindExecutionAsync(execution))!.CapabilityCallOf("refund", "tool:1:c1")!;
        Assert.Equal(("FindOrder", null, null, null), (call.Capability, call.Status, call.ArgumentsJson, call.Sending));
    }
}
