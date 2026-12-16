using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

public class SpaceTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly DateTimeOffset When = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);
    private static readonly Principal Researcher = new(new PrincipalId("Researcher"), CommandOrigin.Agent);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Intruder = new(new PrincipalId("Intruder"), CommandOrigin.Agent);

    [Fact]
    public async Task AMemberMayMessageARecipientItsAutonomyAllows()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);

        var posted = await pipeline.SubmitAsync(Post(Researcher, "post-1", defined.Revision, "Researcher", "Writer", "Two sources agree."));

        Assert.True(posted.Accepted, posted.Message);
        var message = Assert.Single(posted.State!.InteractionsTo("Writer"));
        Assert.Equal(1, message.Sequence);
        Assert.Equal("Two sources agree.", message.Content);
    }

    [Fact]
    public async Task ASecondMessageInTheSpaceIsNumberedAfterTheFirst()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);
        var first = await pipeline.SubmitAsync(Post(Researcher, "post-1", defined.Revision, "Researcher", "Writer", "one"));

        var second = await pipeline.SubmitAsync(Post(Researcher, "post-2", first.State!.Revision, "Researcher", "Writer", "two"));

        Assert.True(second.Accepted, second.Message);
        Assert.Equal([1, 2], second.State!.InteractionsTo("Writer").Select(m => m.Sequence).ToArray());
    }

    [Fact]
    public async Task AMessageWithNoAllowRuleIsDenied()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);

        var denied = await pipeline.SubmitAsync(Post(Writer, "post-1", defined.Revision, "Writer", "Researcher", "hello"));

        Assert.False(denied.Accepted);
        Assert.Equal("default-deny", denied.Rule);
    }

    [Fact]
    public async Task ANonMemberCannotBeMessaged()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);

        var refused = await pipeline.SubmitAsync(Post(Researcher, "post-1", defined.Revision, "Researcher", "Intruder", "hello"));

        Assert.False(refused.Accepted);
        Assert.Equal("not-a-member", refused.Rule);
    }

    [Fact]
    public async Task AnAgentCannotSpeakAsAnotherAgent()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);

        var impersonated = await pipeline.SubmitAsync(Post(Researcher, "post-1", defined.Revision, "Writer", "Researcher", "hello"));

        Assert.False(impersonated.Accepted);
        Assert.Equal("sender-mismatch", impersonated.Rule);
    }

    [Fact]
    public async Task AnInteractionOverTheLimitIsRefused()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);

        var large = await pipeline.SubmitAsync(Post(Researcher, "post-1", defined.Revision, "Researcher", "Writer", new string('x', 4_001)));

        Assert.False(large.Accepted);
        Assert.Equal("interaction-too-large", large.Rule);
    }

    [Fact]
    public async Task AnInteractionReferringToAnUnpublishedArtifactIsRefused()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);
        var command = Build("post-1", defined.Revision, CommandTypes.PostInteraction, Researcher,
            new PostInteractionPayload("Team", "Researcher", "Writer", "message", "see the findings",
                new ArtifactReference("gather", 1, "0000")));

        var refused = await pipeline.SubmitAsync(command);

        Assert.False(refused.Accepted);
        Assert.Equal("artifact-mismatch", refused.Rule);
    }

    [Fact]
    public async Task ASpaceIsDefinedOncePerExecution()
    {
        var (pipeline, _) = Harness();
        var defined = await Defined(pipeline);

        var again = await pipeline.SubmitAsync(Build("define-again", defined.Revision, CommandTypes.DefineSpace, Operator,
            new DefineSpacePayload("Team", "directed", ["Researcher", "Writer"])));

        Assert.False(again.Accepted);
        Assert.Equal("space-exists", again.Rule);
    }

    private static async Task<ExecutionState> Defined(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Build("start", null, CommandTypes.StartExecution, Operator,
            new StartExecutionPayload("MarketBrief", "EU payments")));
        var defined = await pipeline.SubmitAsync(Build("define", started.State!.Revision, CommandTypes.DefineSpace, Operator,
            new DefineSpacePayload("Team", "directed", ["Researcher", "Writer"])));
        Assert.True(defined.Accepted, defined.Message);
        return defined.State!;
    }

    private static CommandEnvelope Post(Principal issuer, string key, long revision, string sender, string recipient, string content) =>
        Build(key, revision, CommandTypes.PostInteraction, issuer,
            new PostInteractionPayload("Team", sender, recipient, "message", content));

    private static CommandEnvelope Build(string key, long? revision, string type, Principal issuer, CommandPayload payload) =>
        new(
            new CommandId("cmd-" + key),
            key,
            type,
            1,
            new SubjectRef(SubjectKinds.Execution, "exec-team"),
            revision,
            issuer,
            Acme,
            new ExecutionId("exec-team"),
            new CorrelationId("corr-1"),
            null,
            payload);

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness()
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Operator.Id, Researcher.Id, Writer.Id, Intruder.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.DefineSpace),
                new Grant(Acme, Researcher.Id, AdmissionActions.Message),
                new Grant(Acme, Writer.Id, AdmissionActions.Message),
                new Grant(Acme, Intruder.Id, AdmissionActions.Message),
            ],
            [new AutonomyConstraint(Researcher.Id, AdmissionActions.MessageTo("Writer"), AutonomyVerdict.Allow)]);
        return (new AdmissionPipeline(store, catalog), store);
    }
}
