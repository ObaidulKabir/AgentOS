using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>A step pins the artifact versions it reads when it begins, and only versions that exist (ADR-0041 decision 4).</summary>
public class StepPinTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly ExecutionId Execution = new("exec-pins");
    private const string Findings = "findings [c1].";

    [Fact]
    public async Task APinnedVersionIsJournaledOnTheStep()
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), Catalog());
        var published = await Published(pipeline);
        var pin = new ArtifactReference("gather", 1, ArtifactHash.Of(Findings));

        var began = await pipeline.SubmitAsync(Begin(published.Revision, [pin]));

        Assert.True(began.Accepted, began.Message);
        var step = began.State!.Steps.Single(journal => journal.WorkItemName == "compose");
        Assert.Equal(pin, Assert.Single(step.Inputs!));
    }

    [Fact]
    public async Task AStepWithNoPinsJournalsNone()
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), Catalog());
        var published = await Published(pipeline);

        var began = await pipeline.SubmitAsync(Begin(published.Revision, null));

        Assert.True(began.Accepted, began.Message);
        Assert.Null(began.State!.Steps.Single(journal => journal.WorkItemName == "compose").Inputs);
    }

    [Fact]
    public async Task APinOfAVersionThatIsNotPublishedIsRefused()
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), Catalog());
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Begin(published.Revision, [new ArtifactReference("gather", 2, ArtifactHash.Of(Findings))]));

        Assert.False(refused.Accepted);
        Assert.Equal("input-mismatch", refused.Rule);
    }

    [Fact]
    public async Task APinWithTheWrongHashIsRefused()
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), Catalog());
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Begin(published.Revision, [new ArtifactReference("gather", 1, ArtifactHash.Of("something else"))]));

        Assert.False(refused.Accepted);
        Assert.Equal("input-mismatch", refused.Rule);
    }

    private static CommandEnvelope Begin(long revision, IReadOnlyList<ArtifactReference>? inputs) =>
        Model("begin-compose", revision, CommandTypes.BeginStep, Operator, new BeginStepPayload("compose", 1, inputs));

    /// <summary>Starts the execution and publishes one version of "gather" through the usual model call path.</summary>
    private static async Task<ExecutionState> Published(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Model("start", null, CommandTypes.StartExecution, Operator,
            new StartExecutionPayload("MarketBrief", "EU payments")));
        var begun = await pipeline.SubmitAsync(Model("begin", started.State!.Revision, CommandTypes.BeginModelCall, Writer,
            new BeginModelCallPayload("gather", "pinned-1", "model:gather", Turn: 1)));
        var answered = await pipeline.SubmitAsync(Model("answer", begun.State!.Revision, CommandTypes.CompleteModelCall, Writer,
            new CompleteModelCallPayload("gather", "pinned-1", Findings)));
        var published = await pipeline.SubmitAsync(Model("publish", answered.State!.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("gather", "Findings", "pinned-1", Findings)));
        Assert.True(published.Accepted, published.Message);
        return published.State!;
    }

    private static CommandEnvelope Model(string key, long? revision, string type, Principal issuer, CommandPayload payload) =>
        new(
            new CommandId("cmd-" + key),
            key,
            type,
            1,
            new SubjectRef(SubjectKinds.Execution, Execution.Value),
            revision,
            issuer,
            Acme,
            Execution,
            new CorrelationId("corr-1"),
            null,
            payload);

    private static AdmissionCatalog Catalog() => new(
        [Operator.Id, Writer.Id],
        [
            new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
            new Grant(Acme, Writer.Id, AdmissionActions.ModelCall),
            new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
        ],
        [
            new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
            new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
        ]);
}
