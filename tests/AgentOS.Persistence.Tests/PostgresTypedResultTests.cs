using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Tests;

namespace AgentOS.Persistence.Tests;

/// <summary>Typed results on PostgreSQL. Every reopening is a new store, so a run that continues reads everything from the database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresTypedResultTests : TypedResultScenarios, IAsyncLifetime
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
        // A host that stopped has closed its connections. The database allows a limited number of them.
        while (_opened.Count > 2)
        {
            _opened[0].Dispose();
            _opened.RemoveAt(0);
        }

        var store = new PostgresExecutionStore(PostgresCollection.ConnectionString);
        _opened.Add(store);
        return store;
    }

    [Fact]
    public async Task ADatabaseFromBeforeFormatsOpensAndItsResultsCanStillBeRead()
    {
        var tenant = new TenantId("acme");
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var execution = new ExecutionId("exec-before-0036");
        var catalog = new AdmissionCatalog(
            [host.Id], [new Grant(tenant, host.Id, AdmissionActions.StartExecution), new Grant(tenant, host.Id, AdmissionActions.PublishArtifact)]);
        CommandEnvelope Command(string key, string type, long? revision, CommandPayload payload) => new(
            new CommandId("cmd-" + key), key, type, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), revision, host, tenant, execution, new CorrelationId("corr"), null, payload);
        var started = await new AdmissionPipeline(Reopen(), catalog).SubmitAsync(Command("start", CommandTypes.StartExecution, null, new StartExecutionPayload("Research", "Is it safe?")));
        var published = await new AdmissionPipeline(Reopen(), catalog).SubmitAsync(
            Command("publish", CommandTypes.PublishArtifact, started.State!.Revision, new PublishArtifactPayload("gather", "Findings", "pinned-1", "Old findings [c1].")));
        Assert.True(published.Accepted, published.Message);

        // The database goes back to what it was before the migration.
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(PostgresCollection.ConnectionString))
        await using (var drop = dataSource.CreateCommand("alter table kernel.artifact drop column format"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(PostgresCollection.ConnectionString);

        var artifact = (await upgraded.FindExecutionAsync(execution))!.LatestArtifact("gather")!;
        Assert.Equal(("Old findings [c1].", null), (artifact.Content, artifact.Format));
        ArtifactHash.Verify(artifact);
    }
}
