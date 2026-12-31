using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>The mark of a checked result, and that nothing written before it existed changes (ADR-0065, point 8).</summary>
public class ArtifactFormatTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly ExecutionId Execution = new("exec-format");

    [Fact]
    public async Task AJsonArtifactCarriesItsFormatInTheStateAndTheEvent()
    {
        var (result, store) = await Publish("json");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal("json", Assert.Single(result.State!.Artifacts).Format);
        Assert.Equal("json", JsonDocument.Parse(await PublishedEvent(store)).RootElement.GetProperty("format").GetString());
    }

    [Fact]
    public async Task ATextArtifactAndItsEventAreAsTheyAlwaysWere()
    {
        var (result, store) = await Publish(null);

        Assert.True(result.Accepted, result.Message);
        Assert.Null(Assert.Single(result.State!.Artifacts).Format);
        Assert.Equal("""{"workItemName":"gather","artifactType":"Findings","offeringId":"pinned-1","content":"{}","version":1}""", await PublishedEvent(store));
    }

    [Theory]
    [InlineData("")]
    [InlineData("JSON")]
    [InlineData("html")]
    public async Task AnyOtherFormatIsRefused(string format)
    {
        var (result, _) = await Publish(format);

        Assert.False(result.Accepted);
        Assert.Equal("format", result.Rule);
        Assert.Empty(result.State?.Artifacts ?? []);
    }

    /// <summary>A parked command is stored as this JSON, and an approval covers its hash (ADR-0056).</summary>
    [Fact]
    public void ACommandWithoutTheNewValuesIsWrittenAsBefore()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        Assert.Equal(
            """{"workItemName":"gather","artifactType":"Findings","offeringId":"pinned-1","content":"text","version":1}""",
            JsonSerializer.Serialize(new PublishArtifactPayload("gather", "Findings", "pinned-1", "text"), web));
        Assert.Equal(
            """{"workItemName":"gather","stepNumber":1,"inputs":null,"agent":null,"withApplicationInput":false}""",
            JsonSerializer.Serialize(new BeginStepPayload("gather", 1), web));
    }

    private static async Task<(AdmissionResult Result, InMemoryExecutionStore Store)> Publish(string? format)
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, new AdmissionCatalog(
            [Host.Id], [new Grant(Acme, Host.Id, AdmissionActions.StartExecution), new Grant(Acme, Host.Id, AdmissionActions.PublishArtifact)]));
        var started = await pipeline.SubmitAsync(Command("start", CommandTypes.StartExecution, null, new StartExecutionPayload("App", "goal")));
        return (await pipeline.SubmitAsync(Command("publish", CommandTypes.PublishArtifact, started.State!.Revision,
            new PublishArtifactPayload("gather", "Findings", "pinned-1", "{}", Format: format))), store);
    }

    private static async Task<string> PublishedEvent(InMemoryExecutionStore store) =>
        (await store.ExecutionEventsAsync(Execution)).Single(item => item.Type == EventTypes.ArtifactPublished).PayloadJson;

    private static CommandEnvelope Command(string key, string type, long? revision, CommandPayload payload) => new(
        new CommandId("cmd-" + key), key, type, 1, new SubjectRef(SubjectKinds.Execution, Execution.Value), revision, Host, Acme, Execution, new CorrelationId("corr"), null, payload);
}
