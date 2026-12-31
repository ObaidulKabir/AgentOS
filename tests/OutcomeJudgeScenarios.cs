using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// Judging an execution's outcome after its work (ADR-0063, points 2, 3, 6, 7, 9 and 14), with scripted answers. The work items and
/// their own contracts pass unless a test says otherwise, so a rejection comes from the outcome alone. Each store runs all of it.
/// </summary>
public abstract class OutcomeJudgeScenarios
{
    private const string Question = "Should we enter the EU market this year?\nAnswer for a small merchant.";
    private const string Findings = "EU rules changed in March. The user wants a history of EU payments.";
    private const string Report = "A history of EU payments.";
    private const string Good = """{"score": 0.9, "confidence": 0.9, "rationale": "It does."}""";
    private const string Bad = """{"score": 0.3, "confidence": 0.9, "rationale": "It never says whether to enter."}""";
    private const string Unsure = """{"score": 0.9, "confidence": 0.2, "rationale": "Hard to say."}""";

    private const string Source = """
        module demo.report

        artifact Findings { notes: Text }
        artifact Report { body: Text }
        capability Gather(question: Text) -> Findings { effects none }
        capability Compose(findings: Findings) -> Report { effects none }
        agent Researcher { role "Collect the facts." provides Gather autonomy { allow call allow publish } }
        agent Writer { role "Write the report." provides Compose autonomy { allow call allow publish } }

        evaluator Supported(subject: Report, findings: Findings) -> Score
          judged by model { rubric = "Score how well the findings support the report." model { require tier >= advanced } }
        evaluator Answers(subject: Report, question: Text) -> Score
          judged by model { rubric = "Score how well the report answers the question." model { require tier >= advanced } }
        evaluator InScope(subject: Report, question: Text) -> Score
          judged by model { rubric = "Score how much of the requested scope is covered." model { require tier >= advanced } }
        evaluator NamesTheMarket(subject: Report) -> Score
          implemented by dotnet "Demo.NamesTheMarket"
          effects none
        evaluator Short(subject: Report) -> Score
          implemented by dotnet "Demo.Short"
          effects none

        contract Sourced(findings: Findings) for Report { require Supported(subject, findings) >= 0.8 }
        contract AnswersTheQuestion(question: Text) for Report {
          require InScope(subject, question) >= 0.8
          require Answers(subject, question) >= 0.8
          require NamesTheMarket(subject) >= 1.0
          advise Short(subject) >= 1.0
        }

        application App {
          input question: Text
          budget { money <= 12 USD }
          objective Answer achievement {
            work gather = Gather(question) by Researcher
            work compose = Compose(gather.output) by Writer accept Sourced(gather.output)
            outcome report = compose.output accept AnswersTheQuestion(question)
          }
        }
        """;

    private const string Setup = """
        {
          "evaluators": {
            "NamesTheMarket": { "builtin": "contains-all", "terms": ["EU"] },
            "Short": { "builtin": "max-length", "chars": 4000 }
          },
          "calibration": { "Supported": "Supported", "Answers": "Answers", "InScope": "InScope" },
          "version": "test",
          "offerings": {
            "pinned-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
            "judge-1": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
          }
        }
        """;

    private static readonly ExecutionId Execution = new("exec-judged");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly Principal Caller = new(new PrincipalId("corp:owner"), CommandOrigin.Human);

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    [Fact]
    public async Task AnOutcomeThatPassesIsAcceptedAtOnceWithoutMoreWork()
    {
        var gateway = new Script(Passing());

        var state = await Run(gateway, completes: true);

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted), (state.Phase, state.Acceptance));
        Assert.Equal(["gather", "compose", "compose#gate:Supported:1", "compose#outcome:InScope:1", "compose#outcome:Answers:1"], gateway.Calls);
        Assert.Equal(["compose", "gather"], state.Steps.Select(step => step.WorkItemName).Order());
        var verdict = Assert.Single(state.OutcomeVerdicts!);
        Assert.Equal((state.OutcomeArtifact!.Version, state.OutcomeArtifact.ContentHash), (verdict.Artifact.Version, verdict.Artifact.ContentHash));
        Assert.Empty(verdict.NotPassed);

        // Built-in criteria run before model ones, and advisory ones last. Each keeps what its result rests on.
        Assert.Equal(["NamesTheMarket", "InScope", "Answers", "Short"], verdict.Results.Select(result => result.Criterion));
        var answers = verdict.Results.Single(result => result.Criterion == "Answers");
        Assert.Equal((QualityOutcomes.Passed, true, 0.9m, ">=", 0.8m, 0.9m, "It does."),
            (answers.Outcome, answers.Mandatory, answers.Score, answers.Operator, answers.Threshold, answers.Confidence, answers.Rationale));
        Assert.False(verdict.Results.Single(result => result.Criterion == "Short").Mandatory);
    }

    [Fact]
    public async Task ARejectedOutcomeFailsTheExecutionAndNamesExactlyTheFailedCriteria()
    {
        var gateway = new Script(Passing()) { ["compose#outcome:Answers:1"] = [Bad] };

        var state = await Run(gateway, completes: false);
        var failure = Failure;

        AssertTheWorkPassed(state);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Rejected), (state.Phase, state.Acceptance));
        Assert.Equal(["Answers"], state.CurrentOutcomeVerdict!.NotPassed);
        Assert.Equal("The outcome 'report' did not pass its contract AnswersTheQuestion. Not passed: Answers.", failure);

        var ended = (await Reopen().ExecutionEventsAsync(Execution))[^1];
        Assert.Equal(EventTypes.ExecutionFailed, ended.Type);
        Assert.Contains("\"acceptance\":\"Rejected\"", ended.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("\"notPassed\":[\"Answers\"]", ended.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryMandatoryCriterionRunsAfterOneFailed()
    {
        // The built-in criterion fails first, and it is the cheapest: a gate would stop there.
        var gateway = new Script(Passing()) { ["compose"] = ["A history of payments."], ["compose#outcome:InScope:1"] = [Bad] };

        var state = await Run(gateway, completes: false);

        AssertTheWorkPassed(state);
        var verdict = state.CurrentOutcomeVerdict!;
        Assert.Equal(
            [("NamesTheMarket", QualityOutcomes.Failed), ("InScope", QualityOutcomes.Failed), ("Answers", QualityOutcomes.Passed)],
            verdict.Results.Select(result => (result.Criterion, result.Outcome)));
        Assert.Equal(["NamesTheMarket", "InScope"], verdict.NotPassed);
        Assert.NotEmpty(verdict.Results[0].Evidence);
        var decided = (await Reopen().ExecutionEventsAsync(Execution)).Single(item => item.Type == EventTypes.OutcomeDecided).PayloadJson;
        Assert.Contains("It never says whether to enter.", decided, StringComparison.Ordinal);
        Assert.Contains("\"threshold\":0.8", decided, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReportOfARejectedOutcomeListsEveryCriterionWithItsEvidenceAndWhatFedIt()
    {
        var gateway = new Script(Passing()) { ["compose"] = ["A history of payments."], ["compose#outcome:InScope:1"] = [Bad] };
        await Run(gateway, completes: false);

        // A host that has just opened the store writes the same report, so it rests on nothing but the record.
        var state = (await Reopen().FindExecutionAsync(Execution))!;
        var report = OutcomeReport.Of(state);

        Assert.Equal((Execution.Value, state.Revision, "Failed", "Rejected"), (report.ExecutionId, report.Revision, report.Phase, report.Acceptance));
        var judged = state.LatestArtifact("compose")!;
        Assert.Equal(new DeclaredOutcome("report", "compose", "AnswersTheQuestion", new OutcomeArtifact("compose", 1, judged.ContentHash)), report.Outcome);
        Assert.Equal(["NamesTheMarket", "InScope"], report.NotPassed);

        Assert.Equal(
            [("NamesTheMarket", "Failed", null), ("InScope", "Failed", "judge-1"), ("Answers", "Passed", "judge-1")],
            report.Criteria.Select(criterion => (criterion.Criterion, criterion.Outcome, criterion.Judge)));
        Assert.Contains("EU", string.Join(' ', report.Criteria[0].Evidence), StringComparison.Ordinal);
        var inScope = report.Criteria[1];
        Assert.Equal((true, 0.3m, ">=", 0.8m, 0.9m, "It never says whether to enter."),
            (inScope.Mandatory, inScope.Score, inScope.Operator, inScope.Threshold, inScope.Confidence, inScope.Rationale));

        var source = Assert.Single(report.FedBy);
        Assert.Equal(("gather", 1, state.LatestArtifact("gather")!.ContentHash), (source.WorkItem, source.Version, source.ContentHash));
        Assert.Equal(["compose"], source.ReadBy);
        Assert.Equal(OutcomeReport.UnknownCause, report.Cause);
    }

    [Fact]
    public async Task OnlyAJudgedOutcomeHasCriteriaAndOnlyARejectedOneHasACause()
    {
        await StopBeforeTheOutcomeIsJudged();
        var open = OutcomeReport.Of((await Reopen().FindExecutionAsync(Execution))!);
        Assert.Equal(("Running", null, null), (open.Phase, open.Acceptance, open.Cause));
        Assert.Equal(1, open.Outcome!.Artifact!.Version);
        Assert.Empty(open.Criteria);

        await Run(new Script(Passing()) { ["compose#outcome:Answers:1"] = [Unsure, Unsure] }, completes: false);
        var undecided = OutcomeReport.Of((await Reopen().FindExecutionAsync(Execution))!);
        Assert.Equal(("Failed", "Inconclusive", null), (undecided.Phase, undecided.Acceptance, undecided.Cause));
        Assert.Equal(["Answers"], undecided.NotPassed);
        var answers = undecided.Criteria.Single(criterion => criterion.Criterion == "Answers");
        Assert.Equal(("Inconclusive", 0.9m, 0.2m), (answers.Outcome, answers.Score, answers.Confidence));
    }

    [Fact]
    public async Task TheJudgeIsGivenTheRecordedInputAndNotAnAgentsRestatement()
    {
        var gateway = new Script(Passing());

        var state = await Run(gateway, completes: true);

        Assert.Equal(Question, state.Input);
        foreach (var judge in gateway.Requests.Where(request => request.WorkItemName.Contains("#outcome:", StringComparison.Ordinal)))
        {
            Assert.Contains("[subject]\n" + Report, judge.InputText, StringComparison.Ordinal);
            Assert.Contains("[question]\n" + Question, judge.InputText, StringComparison.Ordinal);
            Assert.DoesNotContain("The user wants", judge.InputText, StringComparison.Ordinal);
            Assert.Equal("judge-1", judge.OfferingId);
        }
    }

    [Fact]
    public async Task AWorkItemThatFailsItsOwnContractIsHandledThereAndTheOutcomeIsNotJudged()
    {
        var gateway = new Script(Passing()) { ["compose#gate:Supported:1"] = [Bad] };

        var state = await Run(gateway, completes: false);
        var failure = Failure;

        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.NotEvaluated), (state.Phase, state.Acceptance));
        Assert.Null(state.OutcomeArtifact);
        Assert.DoesNotContain(gateway.Calls, call => call.Contains("#outcome:", StringComparison.Ordinal));
        Assert.Contains("Sourced", failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PassingTheWorkItemsContractNeverCountsForTheOutcome()
    {
        // The same contract on both: the work item passes it, and the outcome is still asked about and can still fail.
        var source = Source.Replace("accept Sourced(gather.output)", "accept AnswersTheQuestion(question)", StringComparison.Ordinal);
        var gateway = new Script(Passing())
        {
            ["compose#gate:InScope:1"] = [Good],
            ["compose#gate:Answers:1"] = [Good],
            ["compose#outcome:Answers:1"] = [Bad],
        };

        var state = await Run(gateway, completes: false, source);

        Assert.True(state.GateVerdictOf("compose", 1)!.Passed);
        Assert.Equal(OutcomeAcceptance.Rejected, state.Acceptance);
        Assert.Equal(["Answers"], state.CurrentOutcomeVerdict!.NotPassed);
    }

    [Theory]
    [InlineData("I cannot tell.", "The evaluator's answer is not JSON with a score")]
    [InlineData(Unsure, "the judge's confidence was 0.2")]
    public async Task ACriterionWithoutAUsableAnswerIsAskedAgainAndThenTheOutcomeIsInconclusive(string answer, string why)
    {
        var gateway = new Script(Passing()) { ["compose#outcome:Answers:1"] = [answer, answer] };

        var state = await Run(gateway, completes: false);
        var failure = Failure;

        AssertTheWorkPassed(state);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Inconclusive), (state.Phase, state.Acceptance));
        Assert.Equal(2, gateway.Calls.Count(call => call == "compose#outcome:Answers:1"));
        Assert.Equal(["Answers"], state.CurrentOutcomeVerdict!.NotPassed);
        // The reason says why, and does not repeat what a judge wrote.
        Assert.Equal($"The outcome 'report' could not be judged by its contract AnswersTheQuestion. Not decided: Answers ({why}).", failure);
    }

    [Fact]
    public async Task ASecondUsableAnswerDecidesTheCriterion()
    {
        var gateway = new Script(Passing()) { ["compose#outcome:Answers:1"] = [Unsure, Good] };

        var state = await Run(gateway, completes: true);

        Assert.Equal(OutcomeAcceptance.Accepted, state.Acceptance);
    }

    [Fact]
    public async Task AFailedCriterionRejectsTheOutcomeAlsoWhenAnotherCouldNotBeDecided()
    {
        var gateway = new Script(Passing()) { ["compose#outcome:InScope:1"] = [Unsure, Unsure], ["compose#outcome:Answers:1"] = [Bad] };

        var state = await Run(gateway, completes: false);
        var failure = Failure;

        Assert.Equal(OutcomeAcceptance.Rejected, state.Acceptance);
        Assert.Equal(["Answers", "InScope"], state.CurrentOutcomeVerdict!.NotPassed.Order());
        Assert.Contains("Not passed: Answers. Not decided: InScope (", failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AJudgeThatCannotBeReachedLeavesTheOutcomeInconclusiveAndHidesNoOtherResult()
    {
        var gateway = new Script(Passing()) { ["compose#outcome:InScope:1"] = [null], ["compose#outcome:Answers:1"] = [Good] };

        var state = await Run(gateway, completes: false, maxFailedAttempts: 1);

        AssertTheWorkPassed(state);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Inconclusive), (state.Phase, state.Acceptance));
        Assert.Equal(QualityOutcomes.Passed, state.CurrentOutcomeVerdict!.Results.Single(result => result.Criterion == "Answers").Outcome);
    }

    [Fact]
    public async Task AnAdvisoryCriterionThatNoLongerFitsTheBudgetDoesNotStopTheExecution()
    {
        // Six calls share 12 USD. The first five cost 2.30 each, so the advisory judge, asked last, is refused.
        var gateway = new Script(Passing()) { CostUsd = 2.3m };

        var state = await Run(gateway, completes: true, WithAnAdvisoryJudge);

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted), (state.Phase, state.Acceptance));
        Assert.DoesNotContain("compose#outcome:Supported:1", gateway.Calls);
        Assert.Equal(QualityOutcomes.Inconclusive, state.CurrentOutcomeVerdict!.Results.Single(result => !result.Mandatory).Outcome);
    }

    [Fact]
    public async Task AnAdvisoryJudgeThatFailedIsAskedAgainByALaterRunAndNeverLeavesTheExecutionOpenForGood()
    {
        var open = await Run(new Script(Passing()) { ["compose#outcome:Supported:1"] = [null] }, completes: false, WithAnAdvisoryJudge);
        Assert.Equal(ExecutionPhase.Running, open.Phase);

        // One failure is on record. This run allows two, so the second is the last.
        var ended = await Run(new Script { ["compose#outcome:Supported:1"] = [null] }, completes: false, WithAnAdvisoryJudge, maxFailedAttempts: 2);

        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.NotEvaluated), (ended.Phase, ended.Acceptance));
    }

    private static string WithAnAdvisoryJudge =>
        Source.Replace("advise Short(subject) >= 1.0", "advise Supported(subject, question) >= 0.8", StringComparison.Ordinal)
            .Replace("evaluator Supported(subject: Report, findings: Findings)", "evaluator Supported(subject: Report, findings: Text)", StringComparison.Ordinal)
            .Replace("contract Sourced(findings: Findings)", "contract Sourced(findings: Text)", StringComparison.Ordinal)
            .Replace("accept Sourced(gather.output)", "accept Sourced(question)", StringComparison.Ordinal);

    [Fact]
    public async Task ARunStoppedWhileJudgingContinuesAndRepeatsNoAnsweredCall()
    {
        // The host dies on the second judge call, after the first was answered.
        var stopped = new Script(Passing()) { Stops = "compose#outcome:Answers:1" };
        await Assert.ThrowsAsync<HostStoppedException>(() => Start(stopped));
        var open = (await Reopen().FindExecutionAsync(Execution))!;
        AssertTheWorkPassed(open);
        Assert.Equal((ExecutionPhase.Running, OutcomeAcceptance.NotEvaluated), (open.Phase, open.Acceptance));

        var resumed = new Script { ["compose#outcome:Answers:1"] = [Good] };
        var state = await Run(resumed, completes: true);

        Assert.Equal(["compose#outcome:Answers:1"], resumed.Calls);
        Assert.Equal(OutcomeAcceptance.Accepted, state.Acceptance);
        Assert.Equal(stopped.Requests[^1].IdempotencyKey, resumed.Requests[0].IdempotencyKey);
    }

    [Theory]
    [InlineData(Good, ExecutionPhase.Completed, OutcomeAcceptance.Accepted)]
    [InlineData(Bad, ExecutionPhase.Failed, OutcomeAcceptance.Rejected)]
    public async Task ARunStoppedAfterTheVerdictEndsTheExecutionWithoutAskingAgain(string answer, ExecutionPhase phase, OutcomeAcceptance acceptance)
    {
        await StopBeforeTheOutcomeIsJudged();
        var deployment = Deploy(Source);
        var pipeline = new AdmissionPipeline(Reopen(), deployment.Catalog);
        var judged = await new StandardLoop(pipeline, new Script { ["compose#outcome:InScope:1"] = [Good], ["compose#outcome:Answers:1"] = [answer] })
            .JudgeOutcomeAsync(deployment.Tenant, Execution, new CorrelationId("corr"), deployment.OutcomeWith()!, null!, (await pipeline.FindExecutionAsync(Execution))!);
        Assert.Equal(ExecutionPhase.Running, judged.State!.Phase);

        var gateway = new Script();
        var state = await Run(gateway, completes: phase == ExecutionPhase.Completed);

        Assert.Empty(gateway.Calls);
        Assert.Equal((phase, acceptance), (state.Phase, state.Acceptance));
        Assert.Single(state.OutcomeVerdicts!);
    }

    [Fact]
    public async Task AJudgeCallThatFailedOnceIsRetriedByALaterRun()
    {
        var first = new Script(Passing()) { ["compose#outcome:Answers:1"] = [null] };
        var open = await Run(first, completes: false);
        Assert.Equal((ExecutionPhase.Running, OutcomeAcceptance.NotEvaluated), (open.Phase, open.Acceptance));

        var state = await Run(new Script { ["compose#outcome:Answers:1"] = [Good] }, completes: true);

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted), (state.Phase, state.Acceptance));
    }

    [Theory]
    [InlineData("\"judge-1\": { \"modelFamily\": \"other\"", "\"judge-1\": { \"modelFamily\": \"acme\"", "independent")]
    [InlineData("\"Answers\": \"Answers\", ", "", "no calibration record")]
    public async Task OnlyAnIndependentCalibratedJudgeDecidesTheOutcome(string old, string replacement, string reason)
    {
        // The work item's own contract needs no judge here, so the outcome is what cannot be decided.
        var source = Source.Replace(" accept Sourced(gather.output)", "", StringComparison.Ordinal);
        var gateway = new Script(Passing());

        var state = await Run(gateway, completes: false, source, Setup.Replace(old, replacement, StringComparison.Ordinal));

        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Inconclusive), (state.Phase, state.Acceptance));
        Assert.DoesNotContain("compose#outcome:Answers:1", gateway.Calls);
        Assert.Contains(reason, state.CurrentOutcomeVerdict!.Results.Single(result => result.Criterion == "Answers").Rationale, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOutcomeContractCannotBeDroppedFromARunningExecution()
    {
        await StopBeforeTheOutcomeIsJudged();

        var without = Source.Replace(" accept AnswersTheQuestion(question)", "", StringComparison.Ordinal);
        var open = await Run(new Script(), completes: false, without);
        var failure = Failure;
        Assert.Equal(ExecutionPhase.Running, open.Phase);
        Assert.Contains("AnswersTheQuestion", failure, StringComparison.Ordinal);

        var state = await Run(new Script(Passing()), completes: true);
        Assert.Equal(OutcomeAcceptance.Accepted, state.Acceptance);
    }

    [Fact]
    public async Task AnApplicationThatNowAllowsRepairsStillJudgesAnExecutionThatRecordedNone()
    {
        await StopBeforeTheOutcomeIsJudged();
        Assert.Equal(0, (await Reopen().FindExecutionAsync(Execution))!.Outcome!.MaxRepairs);
        var allows = Source.Replace("advise Short(subject) >= 1.0", "advise Short(subject) >= 1.0 remediate { revise max 2 fail }", StringComparison.Ordinal);
        Assert.NotEqual(Source, allows);
        Assert.Equal(2, Deploy(allows).OutcomeWith()!.Declaration.MaxRepairs);

        var state = await Run(new Script(Passing()), completes: true, allows);

        Assert.Equal((OutcomeAcceptance.Accepted, 0), (state.Acceptance, state.Outcome!.MaxRepairs));
    }

    [Fact]
    public async Task AnOutcomeThatNothingPublishedFailsTheExecutionUnjudged()
    {
        var deployment = Deploy(Source);
        var missing = deployment.OutcomeWith()! with { Declaration = new OutcomeDeclaration("report", "elsewhere", "AnswersTheQuestion") };
        var gateway = new Script(Passing());

        var result = await Start(gateway, deployment, missing);

        Assert.False(result.Completed);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.NotEvaluated), (result.State!.Phase, result.State.Acceptance));
        Assert.DoesNotContain(gateway.Calls, call => call.Contains("#outcome:", StringComparison.Ordinal));
        Assert.Equal("outcome-missing", result.Rejection!.Rule);
    }

    [Fact]
    public async Task AnOutcomeWithoutAContractIsRecordedAndNotEvaluated()
    {
        var gateway = new Script(Passing());

        var state = await Run(gateway, completes: true, Source.Replace(" accept AnswersTheQuestion(question)", "", StringComparison.Ordinal));

        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.NotEvaluated), (state.Phase, state.Acceptance));
        Assert.Equal(new OutcomeDeclaration("report", "compose"), state.Outcome);
        Assert.DoesNotContain(gateway.Calls, call => call.Contains("#outcome:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACancelledExecutionIsNotJudgedFurther()
    {
        var deployment = Deploy(Source);
        var gateway = new Script(Passing());
        gateway.On = async call =>
        {
            if (call == "compose#outcome:InScope:1")
            {
                var pipeline = new AdmissionPipeline(Reopen(), deployment.Catalog);
                var cancelled = await pipeline.SubmitAsync(new CommandEnvelope(
                    new CommandId("cancel"), "cancel", CommandTypes.CancelExecution, 1, new SubjectRef(SubjectKinds.Execution, Execution.Value),
                    (await pipeline.FindExecutionAsync(Execution))!.Revision, Caller, deployment.Tenant, Execution, new CorrelationId("corr"), null, new CancelExecutionPayload("Not needed any more.")));
                Assert.True(cancelled.Accepted, cancelled.Message);
            }
        };

        var result = await Start(gateway, deployment);

        Assert.Equal("Execution was cancelled.", result.Failure);
        Assert.Equal((ExecutionPhase.Cancelled, OutcomeAcceptance.NotEvaluated), (result.State!.Phase, result.State.Acceptance));
        Assert.DoesNotContain("compose#outcome:Answers:1", gateway.Calls);
    }

    [Fact]
    public async Task TheJudgesCallsShareTheMoneyLimitAndARefusedOneIsNotAVerdict()
    {
        // Two work items, the gate's judge and the outcome's two judges: five equal shares of 12 USD.
        var deployment = Deploy(Source);
        Assert.All(deployment.PlanWith("pinned-1"), item => Assert.Equal(2.4m, item.ReserveUsd));
        Assert.Equal(2.4m, deployment.OutcomeWith()!.ReserveUsd);

        var state = await Run(new Script(Passing()) { CostUsd = 3m }, completes: false);
        var failure = Failure;

        AssertTheWorkPassed(state);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.NotEvaluated), (state.Phase, state.Acceptance));
        Assert.StartsWith("The outcome 'report' was not judged: its evaluation was refused at Budget (", failure, StringComparison.Ordinal);
        Assert.Contains("was not judged", (await Reopen().ExecutionEventsAsync(Execution))[^1].PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>Runs the work, and stops the host at the first judge call on the outcome.</summary>
    protected Task StopBeforeTheOutcomeIsJudged() =>
        Assert.ThrowsAsync<HostStoppedException>(() => Start(new Script(Passing()) { Stops = "compose#outcome:InScope:1" }));

    /// <summary>Continues a stopped run, on which every judge would accept the outcome.</summary>
    protected async Task<(LocalRunResult Result, ExecutionState State)> ContinueWithWillingJudges() =>
        (await Start(new Script(Passing())), (await Reopen().FindExecutionAsync(Execution))!);

    /// <summary>The work is done and was accepted on its own terms, so what happens next is about the outcome.</summary>
    private static void AssertTheWorkPassed(ExecutionState state)
    {
        Assert.Equal(2, state.Steps.Count);
        Assert.All(state.Steps, step => Assert.NotNull(step.Outcome));
        Assert.Equal((1, 1), (state.LatestArtifact("gather")!.Version, state.LatestArtifact("compose")!.Version));
        Assert.True(state.GateVerdictOf("compose", 1)!.Passed);
    }

    private static Dictionary<string, string?[]> Passing() => new(StringComparer.Ordinal)
    {
        ["gather"] = [Findings],
        ["compose"] = [Report],
        ["compose#gate:Supported:1"] = [Good],
        ["compose#outcome:InScope:1"] = [Good],
        ["compose#outcome:Answers:1"] = [Good],
    };

    private static Deployment Deploy(string source, string setup = Setup)
    {
        // The records are for scripted judges only; they measure nothing.
        var quality = QualitySetup.Parse(setup, evaluator => CalibrationFixture.Record(Source, evaluator, "judge-1").ToJson());
        var compiled = Deployment.Compile(source, new TenantId("local"), Host, [Caller.Id], quality);
        Assert.True(compiled.Deployment is not null, compiled.Error + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private Task<LocalRunResult> Start(Script gateway, Deployment? deployment = null, OutcomeCheck? outcome = null, int maxFailedAttempts = StandardLoop.DefaultMaxFailedAttempts)
    {
        deployment ??= Deploy(Source);
        return new LocalWorkRunner(new AdmissionPipeline(Reopen(), deployment.Catalog), gateway, maxFailedAttempts).RunPlanAsync(
            deployment.Tenant, deployment.Host, Execution, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), Question,
            outcome: outcome ?? deployment.OutcomeWith());
    }

    private async Task<ExecutionState> Run(Script gateway, bool completes, string source = Source, string setup = Setup, int maxFailedAttempts = StandardLoop.DefaultMaxFailedAttempts)
    {
        var result = await Start(gateway, Deploy(source, setup), maxFailedAttempts: maxFailedAttempts);
        Assert.True(result.Completed == completes, result.Failure ?? "The run completed.");
        Failure = result.Failure ?? "";
        return (await Reopen().FindExecutionAsync(Execution))!;
    }

    private string Failure { get; set; } = "";

    private sealed class HostStoppedException : Exception;

    /// <summary>Answers each call from its own list and keeps every request. A null answer is a call that failed.</summary>
    private sealed class Script : IInferenceGateway
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, Queue<string?>> _answers = new(StringComparer.Ordinal);
        private readonly List<InferenceRequest> _requests = [];

        public Script()
        {
        }

        public Script(Dictionary<string, string?[]> answers)
        {
            foreach (var (call, given) in answers)
            {
                this[call] = given;
            }
        }

        public string?[] this[string call]
        {
            set => _answers[call] = new Queue<string?>(value);
        }

        /// <summary>The call on which the host dies: its request was sent and its answer never arrives.</summary>
        public string? Stops { get; init; }

        public decimal CostUsd { get; init; } = 0.1m;

        public Func<string, Task>? On { get; set; }

        public IReadOnlyList<InferenceRequest> Requests
        {
            get
            {
                lock (_lock)
                {
                    return _requests.ToArray();
                }
            }
        }

        public IReadOnlyList<string> Calls => Requests.Select(request => request.WorkItemName).ToArray();

        public async Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            string? answer;
            lock (_lock)
            {
                _requests.Add(request);
                if (request.WorkItemName == Stops)
                {
                    throw new HostStoppedException();
                }

                answer = _answers.TryGetValue(request.WorkItemName, out var left) && left.Count > 0
                    ? left.Dequeue()
                    : throw new InvalidOperationException($"No answer is scripted for '{request.WorkItemName}'.");
            }

            if (On is not null)
            {
                await On(request.WorkItemName);
            }

            return answer is null
                ? throw new InferenceException("The provider did not answer.")
                : new InferenceResponse(request.OfferingId, Typed(request.WorkItemName, answer), CostUsd);
        }

        /// <summary>The scripted text as the only field of the type that the work item declares.</summary>
        private static string Typed(string call, string answer) => call switch
        {
            "gather" => JsonSerializer.Serialize(new { notes = answer }),
            "compose" => JsonSerializer.Serialize(new { body = answer }),
            _ => answer,
        };

        public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"'{request.WorkItemName}' was not expected to take turns.");
    }
}
