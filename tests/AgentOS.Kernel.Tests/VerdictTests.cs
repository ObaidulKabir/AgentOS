using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>Criterion results and gate verdicts are recorded by the quality engine, never by the producer (ADR-0031, ADR-0044).</summary>
public class VerdictTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Engine = new(new PrincipalId("aos-quality"), CommandOrigin.System);

    [Fact]
    public async Task ACriterionResultIsRecordedForADraft()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);

        var judged = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, QualityOutcomes.Passed, evidence: []));

        Assert.True(judged.Accepted, judged.Message);
        var verdict = judged.State!.VerdictOf("compose", 1, "CitationCoverage")!;
        Assert.True(verdict.Passed);
        Assert.True(verdict.Mandatory);
        Assert.Equal(1m, verdict.Score);
    }

    [Fact]
    public async Task AFailedResultKeepsItsEvidence()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);

        var judged = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, QualityOutcomes.Failed, evidence: ["Uncited: The deadline is March."]));

        Assert.True(judged.Accepted, judged.Message);
        Assert.Equal(["Uncited: The deadline is March."], judged.State!.VerdictOf("compose", 1, "CitationCoverage")!.Evidence);
    }

    [Fact]
    public async Task TheProducingAgentCannotRecordAResultOnItsOwnDraft()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);

        var refused = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, QualityOutcomes.Passed, evidence: [], Writer));

        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Permission, refused.DecidingStage);
    }

    [Fact]
    public async Task AnOutcomeMustBePassedFailedOrInconclusive()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);

        var refused = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, "Maybe", evidence: []));

        Assert.False(refused.Accepted);
        Assert.Equal("outcome", refused.Rule);
    }

    [Fact]
    public async Task AResultNamesADraftThatExists()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);

        var missing = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 2, QualityOutcomes.Passed, evidence: []));

        Assert.False(missing.Accepted);
        Assert.Equal("draft-missing", missing.Rule);
    }

    [Fact]
    public async Task ADraftIsJudgedOnceUnderACriterion()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);
        var first = await pipeline.SubmitAsync(Verdict(draft.Revision, draft: 1, QualityOutcomes.Passed, evidence: []));

        var again = await pipeline.SubmitAsync(Verdict(first.State!.Revision, draft: 1, QualityOutcomes.Failed, evidence: ["x"]));

        Assert.False(again.Accepted);
        Assert.Equal("verdict-exists", again.Rule);
    }

    [Fact]
    public async Task AGateVerdictIsRecordedOncePerDraft()
    {
        var pipeline = Harness();
        var draft = await Drafted(pipeline);

        var decided = await pipeline.SubmitAsync(Gate(draft.Revision, QualityOutcomes.Failed, ["CitationCoverage"]));
        var again = await pipeline.SubmitAsync(Gate(decided.State!.Revision, QualityOutcomes.Passed, []));

        Assert.True(decided.Accepted, decided.Message);
        var verdict = decided.State.GateVerdictOf("compose", 1)!;
        Assert.Equal(("BriefAcceptance", QualityOutcomes.Failed), (verdict.Contract, verdict.Outcome));
        Assert.Equal(["CitationCoverage"], verdict.NotPassed);
        Assert.False(again.Accepted);
        Assert.Equal("verdict-exists", again.Rule);
    }

    private static CommandEnvelope Verdict(long revision, int draft, string outcome, IReadOnlyList<string> evidence, Principal? issuer = null) =>
        Build("verdict-" + draft + "-" + revision, revision, CommandTypes.RecordQualityVerdict, issuer ?? Engine,
            new RecordQualityVerdictPayload("compose", draft, "CitationCoverage", outcome, true, 1m, null, "Every sentence cites a finding.", evidence));

    private static CommandEnvelope Gate(long revision, string outcome, IReadOnlyList<string> notPassed) =>
        Build("gate-" + revision, revision, CommandTypes.RecordGateVerdict, Engine,
            new RecordGateVerdictPayload("compose", 1, "BriefAcceptance", outcome, notPassed));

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

    private static AdmissionPipeline Harness()
    {
        var catalog = new AdmissionCatalog(
            [Operator.Id, Writer.Id, Engine.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Writer.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Engine.Id, AdmissionActions.QualityVerdict),
            ],
            [
                new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            ]);
        return new AdmissionPipeline(new InMemoryExecutionStore(), catalog);
    }
}
