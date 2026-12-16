using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

public class VerdictTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);

    [Fact]
    public async Task AVerdictIsRecordedForADraft()
    {
        var (pipeline, _) = Harness();
        var draft = await Drafted(pipeline);

        var judged = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, passed: true, uncited: []));

        Assert.True(judged.Accepted, judged.Message);
        var verdict = judged.State!.VerdictOf("compose", 1, "citation")!;
        Assert.True(verdict.Passed);
        Assert.Equal(3, verdict.Factual);
    }

    [Fact]
    public async Task AFailedVerdictKeepsItsUncitedSentences()
    {
        var (pipeline, _) = Harness();
        var draft = await Drafted(pipeline);

        var judged = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, passed: false, uncited: ["The deadline is March."]));

        Assert.True(judged.Accepted, judged.Message);
        Assert.Equal(["The deadline is March."], judged.State!.VerdictOf("compose", 1, "citation")!.Uncited);
    }

    [Fact]
    public async Task AVerdictNamesADraftThatExists()
    {
        var (pipeline, _) = Harness();
        var draft = await Drafted(pipeline);

        var missing = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 2, passed: true, uncited: []));

        Assert.False(missing.Accepted);
        Assert.Equal("draft-missing", missing.Rule);
    }

    [Fact]
    public async Task ADraftIsJudgedOnceUnderACriterion()
    {
        var (pipeline, _) = Harness();
        var draft = await Drafted(pipeline);
        var first = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, passed: true, uncited: []));

        var again = await pipeline.SubmitAsync(Verdict(first.State!.Revision, draft: 1, passed: false, uncited: ["x"]));

        Assert.False(again.Accepted);
        Assert.Equal("verdict-exists", again.Rule);
    }

    private static CommandEnvelope Verdict(long revision, int draft, bool passed, IReadOnlyList<string> uncited) =>
        Build("verdict-" + draft + "-" + revision, revision, CommandTypes.RecordQualityVerdict, Writer,
            new RecordQualityVerdictPayload("compose", draft, "citation", passed, 3, uncited, ["c1", "c2"]));

    /// <summary>Starts the execution, and records one answered draft of the compose step.</summary>
    private static async Task<ExecutionState> Drafted(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Build("start", null, CommandTypes.StartExecution, Operator,
            new StartExecutionPayload("MarketBrief", "EU payments")));
        var begun = await pipeline.SubmitAsync(Build("begin", started.State!.Revision, CommandTypes.BeginModelCall, Writer,
            new BeginModelCallPayload("compose", "pinned-1", "model:compose", Turn: 1)));
        var answered = await pipeline.SubmitAsync(Build("answer", begun.State!.Revision, CommandTypes.CompleteModelCall, Writer,
            new CompleteModelCallPayload("compose", "pinned-1", "EU payments are regulated [c1].")));
        Assert.True(answered.Accepted, answered.Message);
        return answered.State!;
    }

    private static CommandEnvelope Build(string key, long? revision, string type, Principal issuer, CommandPayload payload) =>
        new(
            new CommandId("cmd-" + key),
            key,
            type,
            1,
            new SubjectRef(SubjectKinds.Execution, "exec-verdict"),
            revision,
            issuer,
            Acme,
            new ExecutionId("exec-verdict"),
            new CorrelationId("corr-1"),
            null,
            payload);

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness()
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Operator.Id, Writer.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Writer.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
            ],
            [
                new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            ]);
        return (new AdmissionPipeline(store, catalog), store);
    }
}
