using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// The kernel's guard on an execution's outcome (ADR-0063, points 4 to 6). Every command is sent straight to admission, so no runner
/// can hide a missing check. Each store runs all of it.
/// </summary>
public abstract class OutcomeGuardScenarios
{
    private const string Contract = "AnswersTheQuestion";
    private static readonly TenantId Acme = new("acme");
    private static readonly ExecutionId Execution = new("exec-outcome");
    private static readonly OutcomeDeclaration Outcome = new("report", "compose", Contract);

    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly Principal Engine = new(new PrincipalId("aos-quality"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Person = new(new PrincipalId("corp:editor"), CommandOrigin.Human);

    private readonly Clock _clock = new();
    private int _key;

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    [Fact]
    public async Task CompletionWaitsUntilTheOutcomeIsPublished()
    {
        var pipeline = Pipeline();
        var started = await Start(pipeline, Outcome);
        var gathered = await Publish(pipeline, started, "gather", "findings");

        await Refused("outcome-missing", pipeline, gathered, Host, new CompleteExecutionPayload());
    }

    [Fact]
    public async Task CompletionIsRefusedWithoutAVerdict()
    {
        var pipeline = Pipeline();
        var published = await Published(pipeline);

        var state = await Refused("outcome-not-accepted", pipeline, published, Host, new CompleteExecutionPayload());

        Assert.Equal((ExecutionPhase.Running, OutcomeAcceptance.NotEvaluated), (state.Phase, state.Acceptance));
        var refusal = (await Reopen().ExecutionEventsAsync(Execution))[^1];
        Assert.Equal(EventTypes.CommandRejected, refusal.Type);
        Assert.Contains("outcome-not-accepted", refusal.PayloadJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(QualityOutcomes.Failed, OutcomeAcceptance.Rejected)]
    [InlineData(QualityOutcomes.Inconclusive, OutcomeAcceptance.Inconclusive)]
    public async Task CompletionIsRefusedAfterAVerdictThatDidNotPass(string verdict, OutcomeAcceptance acceptance)
    {
        var pipeline = Pipeline();
        var judged = await Judge(pipeline, await Published(pipeline), verdict);

        Assert.Equal(acceptance, judged.Acceptance);
        await Refused("outcome-not-accepted", pipeline, judged, Host, new CompleteExecutionPayload());
    }

    [Fact]
    public async Task CompletionIsRefusedWhenOnlyAnOlderVersionPassed()
    {
        var pipeline = Pipeline();
        var judged = await Judge(pipeline, await Published(pipeline), QualityOutcomes.Passed);
        var replaced = await Publish(pipeline, judged, "compose", "second report", version: 2);

        Assert.Equal((OutcomeAcceptance.Accepted, OutcomeAcceptance.NotEvaluated), (judged.Acceptance, replaced.Acceptance));
        var refused = await Refused("outcome-not-accepted", pipeline, replaced, Host, new CompleteExecutionPayload());

        // A verdict that arrives late for the older version changes nothing either.
        await Refused("verdict-exists", pipeline, refused, Engine, Verdict(judged, QualityOutcomes.Passed));
        var current = await Judge(pipeline, await Current(), QualityOutcomes.Passed);
        var completed = await Admitted(pipeline, current, Host, new CompleteExecutionPayload());

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted, 2), (completed.Phase, completed.Acceptance, completed.OutcomeArtifact!.Version));
    }

    [Fact]
    public async Task ALaterDeploymentWithoutTheContractCannotDropTheCheck()
    {
        var published = await Published(Pipeline());

        // A new host, whose deployment names no outcome, starts the same execution again with the key a resumed run uses.
        var redeployed = Pipeline();
        var resumed = await redeployed.SubmitAsync(Command("start", null, Host, new StartExecutionPayload("Research", "Is it safe?")));

        Assert.True(resumed.Accepted, resumed.Message);
        Assert.Equal(Outcome, (await Current()).Outcome);
        await Refused("outcome-not-accepted", redeployed, published, Host, new CompleteExecutionPayload());
    }

    [Fact]
    public async Task AnAcceptedOutcomeCompletesAndTheLastEventNamesIt()
    {
        var pipeline = Pipeline();
        var judged = await Judge(pipeline, await Published(pipeline), QualityOutcomes.Passed);

        var completed = await Admitted(Pipeline(), judged, Host, new CompleteExecutionPayload());

        Assert.Equal(ExecutionPhase.Completed, completed.Phase);
        var events = await Reopen().ExecutionEventsAsync(Execution);
        var hash = ArtifactHash.Of("report");
        Assert.Equal(
            """{"applicationName":"Research","input":"Is it safe?","outcome":{"name":"report","workItemName":"compose","contract":"AnswersTheQuestion"}}""",
            events[0].PayloadJson);
        Assert.Equal((EventTypes.OutcomeDecided, Engine.Id), (events[^2].Type, events[^2].Actor.Id));
        Assert.Equal(
            $$$"""{"outcomeName":"report","workItemName":"compose","version":1,"contentHash":"{{{hash}}}","contract":"AnswersTheQuestion","outcome":"Passed","notPassed":[],"results":[{"criterion":"Complete","outcome":"Passed","mandatory":true,"score":0.75,"operator":"\u003E=","threshold":0.8,"confidence":0.9,"rationale":"One region is missing.","evidence":["Missing: UK"]}]}""",
            events[^2].PayloadJson);
        Assert.Equal(EventTypes.ExecutionCompleted, events[^1].Type);
        Assert.Equal(
            $$$"""{"acceptance":"Accepted","outcome":{"name":"report","workItemName":"compose","contract":"AnswersTheQuestion","artifact":{"version":1,"contentHash":"{{{hash}}}"},"notPassed":[]}}""",
            events[^1].PayloadJson);
    }

    [Fact]
    public async Task AVerdictFromTheWritingAgentIsRefusedAndRecorded()
    {
        var pipeline = Pipeline();
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Command("agent", published.Revision, Writer, Verdict(published, QualityOutcomes.Passed)));

        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Permission, refused.DecidingStage);
        var recorded = (await Reopen().TenantRejectionsAsync(Acme)).Last(happened => happened.ExecutionId == Execution);
        Assert.Equal((EventTypes.CommandRejected, Writer.Id), (recorded.Type, recorded.Actor.Id));
        await Refused("outcome-not-accepted", pipeline, published, Host, new CompleteExecutionPayload());
    }

    [Fact]
    public async Task NoGrantLetsAnAgentOrAPersonAcceptTheOutcome()
    {
        var pipeline = Pipeline(
            grants: [new Grant(Acme, Writer.Id, AdmissionActions.QualityVerdict), new Grant(Acme, Person.Id, AdmissionActions.QualityVerdict)],
            autonomy: [new AutonomyConstraint(Writer.Id, AdmissionActions.QualityVerdict, AutonomyVerdict.Allow)]);
        var published = await Published(pipeline);

        var afterAgent = await Refused("outcome-verdict-not-runtime", pipeline, published, Writer, Verdict(published, QualityOutcomes.Passed));
        var afterPerson = await Refused("outcome-verdict-not-runtime", pipeline, afterAgent, Person, Verdict(published, QualityOutcomes.Passed));

        Assert.Equal(OutcomeAcceptance.NotEvaluated, afterPerson.Acceptance);
        var refusals = (await Reopen().ExecutionEventsAsync(Execution)).Where(happened => happened.Type == EventTypes.CommandRejected);
        Assert.Equal([Writer.Id, Person.Id], refusals.Select(happened => happened.Actor.Id).ToArray());
    }

    [Fact]
    public async Task TheHostThatRunsTheWorkCannotJudgeIt()
    {
        var pipeline = Pipeline();
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Command("host", published.Revision, Host, Verdict(published, QualityOutcomes.Passed)));

        Assert.Equal((false, AdmissionStage.Permission), (refused.Accepted, refused.DecidingStage));
    }

    [Fact]
    public async Task AVerdictIsAboutTheRecordedContractAndAPublishedVersion()
    {
        var pipeline = Pipeline();
        var state = await Publish(pipeline, await Published(pipeline), "gather", "findings");
        var good = Verdict(state, QualityOutcomes.Passed);

        state = await Refused("outcome-mismatch", pipeline, state, Engine, good with { Contract = "AnEasierContract" });
        state = await Refused("outcome-mismatch", pipeline, state, Engine, good with { Artifact = new ArtifactReference("gather", 1, ArtifactHash.Of("findings")) });
        state = await Refused("artifact-missing", pipeline, state, Engine, good with { Artifact = good.Artifact with { Version = 2 } });
        state = await Refused("reference-mismatch", pipeline, state, Engine, good with { Artifact = good.Artifact with { ContentHash = ArtifactHash.Of("another report") } });

        Assert.Empty(state.OutcomeVerdicts ?? []);
    }

    [Theory]
    [InlineData(QualityOutcomes.Failed)]
    [InlineData(QualityOutcomes.Passed)]
    public async Task ADecidedVersionIsNotJudgedAgain(string first)
    {
        var pipeline = Pipeline();
        var judged = await Judge(pipeline, await Published(pipeline), first);

        await Refused("verdict-exists", pipeline, judged, Engine, Verdict(judged, first == QualityOutcomes.Passed ? QualityOutcomes.Failed : QualityOutcomes.Passed));
    }

    [Fact]
    public async Task AnInconclusiveVersionMayBeJudgedAgain()
    {
        var pipeline = Pipeline();
        var unclear = await Judge(pipeline, await Published(pipeline), QualityOutcomes.Inconclusive);

        var judged = await Judge(pipeline, unclear, QualityOutcomes.Passed);

        Assert.Equal([QualityOutcomes.Inconclusive, QualityOutcomes.Passed], (await Current()).OutcomeVerdicts!.Select(verdict => verdict.Outcome).ToArray());
        Assert.Equal(ExecutionPhase.Completed, (await Admitted(pipeline, judged, Host, new CompleteExecutionPayload())).Phase);
    }

    [Fact]
    public async Task AVerdictFollowsFromTheResultsItCarries()
    {
        const string Contradicts = "verdict-contradicts-results";
        var pipeline = Pipeline();
        var published = await Published(pipeline);
        var passed = Verdict(published, QualityOutcomes.Passed);
        var failed = Verdict(published, QualityOutcomes.Failed);
        (string Rule, RecordOutcomeVerdictPayload Verdict)[] wrong =
        [
            ("outcome", passed with { Outcome = "Maybe" }),
            (Contradicts, passed with { NotPassed = ["Complete"] }),
            (Contradicts, passed with { Results = failed.Results }),
            (Contradicts, failed with { Results = passed.Results }),
            (Contradicts, failed with { NotPassed = [] }),
            (Contradicts, failed with { NotPassed = ["Complete", "Another"] }),
            (Contradicts, failed with { Outcome = QualityOutcomes.Inconclusive }),
            (Contradicts, failed with { Results = [Result("Complete", QualityOutcomes.Failed, mandatory: false)] }),
            (Contradicts, failed with { Results = [Result("Complete", QualityOutcomes.Inconclusive)] }),
            ("results", passed with { Results = null! }),
            ("results", passed with { Results = [Result("Complete", "Maybe")] }),
            ("criterion", passed with { Results = [.. passed.Results, .. passed.Results] }),
            ("criterion", passed with { Results = [Result(" ", QualityOutcomes.Passed)] }),
            ("score", passed with { Results = [passed.Results[0] with { Score = 1.5m }] }),
            ("score", passed with { Results = [passed.Results[0] with { Confidence = -0.1m }] }),
            ("field-too-long", passed with { Results = [passed.Results[0] with { Rationale = new string('x', AdmissionPipeline.MaxReasonLength + 1) }] }),
        ];

        foreach (var (rule, verdict) in wrong)
        {
            var refused = await pipeline.SubmitAsync(Command($"wrong-{++_key}", published.Revision, Engine, verdict));
            Assert.Equal((false, AdmissionStage.Envelope, rule), (refused.Accepted, refused.DecidingStage, refused.Rule));
        }

        Assert.Empty((await Current()).OutcomeVerdicts ?? []);
    }

    [Fact]
    public async Task TheResultsBehindAVerdictAreKept()
    {
        var pipeline = Pipeline();
        var published = await Published(pipeline);
        OutcomeCriterionResult[] results =
        [
            Result("Complete", QualityOutcomes.Failed),
            Result("Clear", QualityOutcomes.Inconclusive) with { Score = null, Operator = null, Threshold = null, Confidence = null, Rationale = null, Evidence = [] },
            Result("Short", QualityOutcomes.Failed, mandatory: false),
        ];

        await Admitted(pipeline, published, Engine, Verdict(published, QualityOutcomes.Failed) with { NotPassed = ["Complete", "Clear"], Results = results });

        var kept = (await Current()).CurrentOutcomeVerdict!.Results;
        Assert.Equal(results.Select(result => result with { Evidence = [] }), kept.Select(result => result with { Evidence = [] }));
        Assert.Equal(["Missing: UK"], kept[0].Evidence);
        Assert.Contains("One region is missing.", (await Reopen().ExecutionEventsAsync(Execution))[^1].PayloadJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "compose", "AnswersTheQuestion", "outcome-name")]
    [InlineData("report", " ", "AnswersTheQuestion", "outcome-work-item")]
    [InlineData("report", "compose", "", "outcome-contract")]
    public async Task AnOutcomeIsRecordedWithItsNames(string name, string workItem, string contract, string rule)
    {
        var refused = await Pipeline().SubmitAsync(Command(
            "start", null, Host, new StartExecutionPayload("Research", "Is it safe?", Outcome: new OutcomeDeclaration(name, workItem, contract))));

        Assert.Equal((false, rule), (refused.Accepted, refused.Rule));
    }

    [Fact]
    public async Task AnExecutionWithoutAnOutcomeCompletesAsBefore()
    {
        var pipeline = Pipeline();
        var published = await Publish(pipeline, await Start(pipeline, outcome: null), "compose", "report");

        await Refused("outcome-contract-missing", pipeline, published, Engine, Verdict(published, QualityOutcomes.Passed));
        var completed = await Admitted(pipeline, await Current(), Host, new CompleteExecutionPayload());

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.NotEvaluated), (completed.Phase, completed.Acceptance));
        var events = await Reopen().ExecutionEventsAsync(Execution);
        Assert.Equal("""{"applicationName":"Research","input":"Is it safe?"}""", events[0].PayloadJson);
        Assert.Equal("""{"acceptance":"NotEvaluated"}""", events[^1].PayloadJson);
    }

    [Fact]
    public async Task AnOutcomeWithoutAContractNeedsOnlyItsArtifact()
    {
        var pipeline = Pipeline();
        var started = await Start(pipeline, Outcome with { Contract = null });

        var refused = await Refused("outcome-missing", pipeline, started, Host, new CompleteExecutionPayload());
        var completed = await Admitted(pipeline, await Publish(pipeline, refused, "compose", "report"), Host, new CompleteExecutionPayload());

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.NotEvaluated), (completed.Phase, completed.Acceptance));
        Assert.Contains("\"version\":1", (await Reopen().ExecutionEventsAsync(Execution))[^1].PayloadJson, StringComparison.Ordinal);
    }

    public static TheoryData<string, string?, OutcomeAcceptance> Endings()
    {
        var data = new TheoryData<string, string?, OutcomeAcceptance>();
        foreach (var ending in new[] { EventTypes.ExecutionFailed, EventTypes.ExecutionCancelled, TimerPurposes.Deadline })
        {
            data.Add(ending, null, OutcomeAcceptance.NotEvaluated);
            data.Add(ending, QualityOutcomes.Passed, OutcomeAcceptance.Accepted);
            data.Add(ending, QualityOutcomes.Failed, OutcomeAcceptance.Rejected);
            data.Add(ending, QualityOutcomes.Inconclusive, OutcomeAcceptance.Inconclusive);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task EveryOtherEndingRecordsHowTheOutcomeStands(string ending, string? verdict, OutcomeAcceptance acceptance)
    {
        var pipeline = Pipeline();
        var state = await Published(pipeline);
        if (verdict is not null)
        {
            state = await Judge(pipeline, state, verdict);
        }

        if (ending == TimerPurposes.Deadline)
        {
            state = await Admitted(pipeline, state, Host, new SetTimerPayload("deadline", TimerPurposes.Deadline, _clock.Now.AddMinutes(1)));
            _clock.Now = _clock.Now.AddMinutes(2);
        }

        await Admitted(pipeline, state, Host, ending switch
        {
            EventTypes.ExecutionFailed => new FailExecutionPayload("no repair is left"),
            EventTypes.ExecutionCancelled => new CancelExecutionPayload("no longer needed"),
            _ => new FireTimerPayload("deadline"),
        });

        var ended = await Current();
        Assert.Equal((ending == EventTypes.ExecutionCancelled ? ExecutionPhase.Cancelled : ExecutionPhase.Failed, acceptance), (ended.Phase, ended.Acceptance));
        var last = (await Reopen().ExecutionEventsAsync(Execution))[^1].PayloadJson;
        Assert.Contains($"\"acceptance\":\"{acceptance}\"", last, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"", last, StringComparison.Ordinal);
        Assert.Contains(verdict is QualityOutcomes.Failed or QualityOutcomes.Inconclusive ? "\"notPassed\":[\"Complete\"]" : "\"notPassed\":[]", last, StringComparison.Ordinal);
    }

    private AdmissionPipeline Pipeline(IEnumerable<Grant>? grants = null, IEnumerable<AutonomyConstraint>? autonomy = null) =>
        new(Reopen(), new AdmissionCatalog(
            [Host.Id, Engine.Id, Writer.Id, Person.Id],
            [
                .. new[]
                {
                    AdmissionActions.StartExecution, AdmissionActions.CancelExecution, AdmissionActions.CompleteExecution, AdmissionActions.FailExecution,
                    AdmissionActions.SetTimer, AdmissionActions.FireTimer,
                }.Select(action => new Grant(Acme, Host.Id, action)),
                new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Writer.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Engine.Id, AdmissionActions.QualityVerdict),
                .. grants ?? [],
            ],
            [
                new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
                new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                .. autonomy ?? [],
            ]), clock: _clock);

    private async Task<ExecutionState> Current() => (await Reopen().FindExecutionAsync(Execution))!;

    private static async Task<ExecutionState> Start(AdmissionPipeline pipeline, OutcomeDeclaration? outcome)
    {
        var started = await pipeline.SubmitAsync(Command("start", null, Host, new StartExecutionPayload("Research", "Is it safe?", Outcome: outcome)));
        Assert.True(started.Accepted, started.Message);
        return started.State!;
    }

    /// <summary>An execution that must produce the outcome, with its first version published and not judged.</summary>
    private async Task<ExecutionState> Published(AdmissionPipeline pipeline) =>
        await Publish(pipeline, await Start(pipeline, Outcome), "compose", "report");

    private async Task<ExecutionState> Publish(AdmissionPipeline pipeline, ExecutionState state, string workItem, string content, int version = 1)
    {
        state = await Admitted(pipeline, state, Writer, new BeginModelCallPayload(workItem, "pinned-1", $"model:{workItem}:{version}", Turn: version));
        state = await Admitted(pipeline, state, Writer, new CompleteModelCallPayload(workItem, "pinned-1", content));
        return await Admitted(pipeline, state, Writer, new PublishArtifactPayload(workItem, "Text", "pinned-1", content, version));
    }

    private Task<ExecutionState> Judge(AdmissionPipeline pipeline, ExecutionState state, string outcome) =>
        Admitted(pipeline, state, Engine, Verdict(state, outcome));

    private static RecordOutcomeVerdictPayload Verdict(ExecutionState state, string outcome)
    {
        var artifact = state.LatestArtifact("compose")!;
        return new RecordOutcomeVerdictPayload(
            new ArtifactReference("compose", artifact.Version, artifact.ContentHash), Contract, outcome,
            outcome is QualityOutcomes.Failed or QualityOutcomes.Inconclusive ? ["Complete"] : [], [Result("Complete", outcome)]);
    }

    private static OutcomeCriterionResult Result(string criterion, string outcome, bool mandatory = true) =>
        new(criterion, outcome, mandatory, 0.75m, ">=", 0.8m, 0.9m, "One region is missing.", ["Missing: UK"]);

    private async Task<ExecutionState> Admitted(AdmissionPipeline pipeline, ExecutionState state, Principal issuer, CommandPayload payload)
    {
        var result = await pipeline.SubmitAsync(Command($"{payload.GetType().Name}-{++_key}", state.Revision, issuer, payload));
        Assert.True(result.Accepted, $"{payload.GetType().Name}: {result.Rule}: {result.Message}");
        return result.State!;
    }

    /// <summary>Sends a command that admission must refuse for its state, and returns the execution with the refusal in its log.</summary>
    private async Task<ExecutionState> Refused(string rule, AdmissionPipeline pipeline, ExecutionState state, Principal issuer, CommandPayload payload)
    {
        var result = await pipeline.SubmitAsync(Command($"{payload.GetType().Name}-{++_key}", state.Revision, issuer, payload));
        Assert.Equal((false, AdmissionStage.StateValidity, rule), (result.Accepted, result.DecidingStage, result.Rule));
        return result.State!;
    }

    private static CommandEnvelope Command(string key, long? revision, Principal issuer, CommandPayload payload) =>
        new(new CommandId("cmd-" + key), key, payload.GetType().Name[..^"Payload".Length], 1, new SubjectRef(SubjectKinds.Execution, Execution.Value),
            revision, issuer, Acme, Execution, new CorrelationId("corr-1"), null, payload);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
