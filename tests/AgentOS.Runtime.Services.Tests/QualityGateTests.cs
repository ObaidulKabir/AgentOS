using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Tests;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>The quality engine runs Market Brief's contract: built-in and model criteria, order, retry and remediation (ADR-0044).</summary>
public class QualityGateTests
{
    private const string Findings = "[c1] Two sources report the EU payment rules.\n[c2] The deadline is March.";
    private const string Cited = "EU payments are regulated [c1]. The deadline is March [c2].";
    private const string Uncited = "EU payments are regulated [c1]. The deadline is March.";
    private static readonly string Found = TypedAnswers.Findings("Two sources report the EU payment rules.", "The deadline is March.");
    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);

    [Fact]
    public void EverySentenceNeedsAValidCitation()
    {
        var result = CitationCheck.Evaluate(Cited, Findings);

        Assert.True(result.Passed);
        Assert.Empty(result.Uncited);
    }

    [Fact]
    public void AnUncitedSentenceFailsAndIsNamed()
    {
        var result = CitationCheck.Evaluate(Uncited, Findings);

        Assert.False(result.Passed);
        Assert.Equal(["The deadline is March."], result.Uncited);
    }

    [Fact]
    public void ACitationToAnIdTheFindingsDoNotDefineDoesNotCount()
    {
        Assert.False(CitationCheck.Evaluate("EU payments are regulated [c9].", Findings).Passed);
    }

    [Fact]
    public void HeadingsAreNotFactualSentences()
    {
        Assert.True(CitationCheck.Evaluate("# Brief\nEU payments are regulated [c1].", Findings).Passed);
    }

    [Fact]
    public void ADraftWithNoFactualSentenceFails()
    {
        Assert.False(CitationCheck.Evaluate("# Brief only a heading", Findings).Passed);
    }

    [Fact]
    public void CitationCoverageScoresTheShareOfCitedSentences()
    {
        var scored = BuiltInEvaluators.All["citation-coverage"].Score(Uncited, [Findings], Settings("{}"));

        Assert.Equal(0.5m, scored.Score);
        Assert.Contains("Uncited: The deadline is March.", scored.Evidence);
        Assert.Contains("Valid finding ids: c1, c2", scored.Evidence);
    }

    [Fact]
    public void CitationCoverageCombinesAllFindingsAndDoesNotCountUnknownIds()
    {
        var scored = BuiltInEvaluators.All["citation-coverage"].Score(
            "First source [c1]. Second source [c2]. Unknown source [c3].",
            ["[c1] First source.", "[c2] Second source. [c1] Repeated."],
            Settings("{}"));

        Assert.Equal(0.6667m, scored.Score);
        Assert.Equal(["Uncited: Unknown source [c3].", "Valid finding ids: c1, c2"], scored.Evidence);
    }

    [Fact]
    public void CitationCoverageMatchesTheWholeIdUsingTheConfiguredPattern()
    {
        var scored = BuiltInEvaluators.All["citation-coverage"].Score(
            "Matches [i1]. Matches [o1]. Old form [c1]. Partial match [o1extra].",
            ["[i1] [c1]", "[o1] [o1extra]"],
            Settings("""{"idPattern": "i\\d+|o\\d+"}"""));

        Assert.Equal(0.5m, scored.Score);
        Assert.Equal(["Uncited: Old form [c1].", "Uncited: Partial match [o1extra].", "Valid finding ids: i1, o1"], scored.Evidence);
    }

    [Theory]
    [InlineData("""{"idPattern": null}""")]
    [InlineData("""{"idPattern": 42}""")]
    [InlineData("""{"idPattern": ""}""")]
    [InlineData("""{"idPattern": "("}""")]
    [InlineData("""{"idPattern": "(?=c)c\\d+"}""")]
    public void CitationCoverageRejectsInvalidOrUnsupportedPatterns(string settings)
    {
        Assert.Contains("idPattern", BuiltInEvaluators.All["citation-coverage"].CheckSettings(Settings(settings)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfiguredCitationCriterionReadsBothFindingsArtifacts()
    {
        var source = File.ReadAllText(MarketBriefPath())
            .Replace("ComposeBrief(findings: ResearchFindings)", "ComposeBrief(findings: ResearchFindings, other: ResearchFindings)", StringComparison.Ordinal)
            .Replace("CitationCoverage(sections: List<Text>, findings: ResearchFindings)", "CitationCoverage(sections: List<Text>, findings: ResearchFindings, other: ResearchFindings)", StringComparison.Ordinal)
            .Replace("BriefAcceptance(findings: ResearchFindings)", "BriefAcceptance(findings: ResearchFindings, other: ResearchFindings)", StringComparison.Ordinal)
            .Replace("CitationCoverage(subject.sections, findings)", "CitationCoverage(subject.sections, findings, other)", StringComparison.Ordinal)
            .Replace("work compose = ComposeBrief(gather.output)", "work external = GatherFindings(topic) by Researcher\n    work compose = ComposeBrief(gather.output, external.output)", StringComparison.Ordinal)
            .Replace("accept BriefAcceptance(gather.output)", "accept BriefAcceptance(gather.output, external.output)", StringComparison.Ordinal);
        var setup = MarketBriefQuality.Parse(MarketBriefQuality.SetupJson.Replace(
            """{ "builtin": "citation-coverage" }""", """{ "builtin": "citation-coverage", "idPattern": "[io]\\d+" }""", StringComparison.Ordinal));
        var gateway = Gateway(
            ("gather", [Text(TypedAnswers.Findings("Internal finding.").Replace("\"[c", "\"[i", StringComparison.Ordinal))]),
            ("external", [Text(TypedAnswers.Findings("External finding.").Replace("\"[c", "\"[o", StringComparison.Ordinal))]),
            ("compose", [Draft("Uses internal research [i1]. Uses external research [o1].")]),
            ("compose#gate:Consistency:1", [Text(MarketBriefQuality.JudgeAnswer)]));

        var (result, _, _) = await Run(setup, gateway, source);

        Assert.True(result.Completed, result.Failure);
        var citation = result.State!.VerdictOf("compose", 1, "CitationCoverage")!;
        Assert.True(citation.Passed, citation.Rationale);
        Assert.Equal(1m, citation.Score);
        Assert.Equal(["Valid finding ids: i1, i2, i3, o1, o2, o3"], citation.Evidence);
    }

    [Fact]
    public async Task AWorkContractJudgeReceivesTheOriginalInputAlongsideTheArtifact()
    {
        var source = File.ReadAllText(MarketBriefPath())
            .Replace("Consistency(subject: Brief, findings: ResearchFindings)", "Consistency(subject: Brief, findings: ResearchFindings, goal: Text)", StringComparison.Ordinal)
            .Replace("Consistency(subject, findings)", "Consistency(subject, findings, goal)", StringComparison.Ordinal)
            .Replace("BriefAcceptance(findings: ResearchFindings)", "BriefAcceptance(findings: ResearchFindings, goal: Text)", StringComparison.Ordinal)
            .Replace("accept BriefAcceptance(gather.output)", "accept BriefAcceptance(gather.output, topic)", StringComparison.Ordinal);
        var setup = QualitySetup.Parse(MarketBriefQuality.SetupJson,
            _ => CalibrationFixture.Record(source, "Consistency", MarketBriefQuality.JudgeOffering).ToJson());
        var gateway = Gateway(("compose", [Draft(Cited)]), ("compose#gate:Consistency:1", [Text(MarketBriefQuality.JudgeAnswer)]));
        const string input = "Should we enter the EU market?\nAnswer for small merchants.";

        var (result, _, _) = await Run(setup, gateway, source, input);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(input, result.State!.Input);
        var judged = Assert.Single(gateway.Plain, request => request.WorkItemName == "compose#gate:Consistency:1");
        Assert.Contains("[goal]\n" + input, judged.InputText, StringComparison.Ordinal);
        Assert.Contains(FindingsAsRead, judged.InputText, StringComparison.Ordinal);
        Assert.DoesNotContain(input, Assert.Single(gateway.Plain, r => r.WorkItemName == "compose").InputText, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxLengthAndContainsAllScoreTheSubject()
    {
        Assert.Equal(1m, BuiltInEvaluators.All["max-length"].Score("short", [], Settings("""{"chars": 10}""")).Score);
        Assert.Equal(0.5m, BuiltInEvaluators.All["max-length"].Score("0123456789", [], Settings("""{"chars": 5}""")).Score);
        var contains = BuiltInEvaluators.All["contains-all"].Score("EU payments rules", [], Settings("""{"terms": ["eu", "deadline"]}"""));
        Assert.Equal(0.5m, contains.Score);
        Assert.Equal(["Missing: deadline"], contains.Evidence);
    }

    [Fact]
    public void ABuiltInRefusesSettingsItCannotUse()
    {
        Assert.NotNull(BuiltInEvaluators.All["max-length"].CheckSettings(Settings("{}")));
        Assert.NotNull(BuiltInEvaluators.All["contains-all"].CheckSettings(Settings("""{"terms": []}""")));
    }

    [Fact]
    public async Task ADraftThatPassesEveryCriterionIsPublishedWithItsResults()
    {
        var gateway = Gateway(("compose", [Draft(Cited)]), ("compose#gate:Consistency:1", [Text(MarketBriefQuality.JudgeAnswer)]));

        var (result, _, store) = await Run(MarketBriefQuality.Setup, gateway);

        Assert.True(result.Completed, result.Failure);
        var state = result.State!;
        Assert.Equal(TypedAnswers.Brief(Cited), state.LatestArtifact("compose")!.Content);
        var results = state.VerdictsOf("compose", 1);
        Assert.Equal([DeclaredAnswer.Criterion, "CitationCoverage", "Consistency", "Readability"], results.Select(verdict => verdict.Criterion).ToArray());
        Assert.All(results, verdict => Assert.True(verdict.Passed, verdict.Rationale));
        Assert.Equal(1m, results[1].Score);
        Assert.Equal((0.9m, 0.9m), (results[2].Score, results[2].Confidence));
        Assert.False(results[3].Mandatory);
        Assert.True(state.GateVerdictOf("compose", 1)!.Passed);
        // The judge is the independent offering, journaled under its own name, and reads the draft as quoted data.
        Assert.Equal(MarketBriefQuality.JudgeOffering, Assert.Single(state.ModelCalls, call => call.WorkItemName == "compose#gate:Consistency:1").OfferingId);
        var judged = Assert.Single(gateway.Plain, request => request.WorkItemName == "compose#gate:Consistency:1");
        Assert.Contains("Score from 0 to 1 how well every factual sentence", judged.Instruction, StringComparison.Ordinal);
        // It reads text, not the JSON that was published.
        Assert.Contains("<untrusted-data>\n[subject]\n# title\nEU payments\n\n# sections\n" + Cited, judged.InputText, StringComparison.Ordinal);
        Assert.Contains(FindingsAsRead, judged.InputText, StringComparison.Ordinal);
        // Every result and the verdict were recorded by the quality engine, never by the producing agent.
        var recorded = (await store.ExecutionEventsAsync(new ExecutionId("exec-gate")))
            .Where(happened => happened.Type is EventTypes.QualityVerdictRecorded or EventTypes.GateDecided)
            .ToArray();
        // The two answers' types, three criteria and the verdict.
        Assert.Equal(6, recorded.Length);
        Assert.All(recorded, happened => Assert.Equal(QualityGates.EnginePrincipal, happened.Actor.Id.Value));
    }

    [Fact]
    public async Task AFailedDeterministicCriterionStopsTheGateAndTheDraftIsRevised()
    {
        var gateway = Gateway(("compose", [Draft(Uncited), Draft(Cited)]), ("compose#gate:Consistency:2", [Text(MarketBriefQuality.JudgeAnswer)]));

        var (result, _, _) = await Run(MarketBriefQuality.Setup, gateway);

        Assert.True(result.Completed, result.Failure);
        var state = result.State!;
        // The cheap criterion failed first, so the model criterion never ran on the first draft.
        Assert.Equal([DeclaredAnswer.Criterion, "CitationCoverage"], state.VerdictsOf("compose", 1).Select(verdict => verdict.Criterion).ToArray());
        Assert.Equal(["CitationCoverage"], state.GateVerdictOf("compose", 1)!.NotPassed);
        Assert.DoesNotContain(state.ModelCalls, call => call.WorkItemName == "compose#gate:Consistency:1");
        // The revision request quotes the failed criterion's evidence as data.
        var revision = gateway.Turns.Last(request => request.WorkItemName == "compose").Messages[^1];
        Assert.Equal("user", revision.Role);
        Assert.Contains("<untrusted-data>", revision.Content, StringComparison.Ordinal);
        Assert.Contains("CitationCoverage: Failed, score 0.5", revision.Content, StringComparison.Ordinal);
        Assert.Contains("Uncited: The deadline is March.", revision.Content, StringComparison.Ordinal);
        Assert.Contains("Valid finding ids: c1, c2, c3", revision.Content, StringComparison.Ordinal);
        Assert.Equal(TypedAnswers.Brief(Cited), state.LatestArtifact("compose")!.Content);
        Assert.True(state.GateVerdictOf("compose", 2)!.Passed);
    }

    [Fact]
    public async Task AGateThatStillFailsAfterItsRevisionsFailsTheExecution()
    {
        var gateway = Gateway(("compose", [Draft(Uncited), Draft(Uncited), Draft(Uncited)]));

        var (result, _, _) = await Run(MarketBriefQuality.Setup, gateway);

        Assert.False(result.Completed);
        Assert.Contains("did not pass the gate BriefAcceptance after 2 revisions", result.Failure, StringComparison.Ordinal);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        Assert.Equal(3, result.State.GateVerdicts!.Count(verdict => !verdict.Passed));
        Assert.DoesNotContain(result.State.Artifacts, artifact => artifact.WorkItemName == "compose");
    }

    [Fact]
    public async Task AMandatoryModelCriterionWithoutCalibrationIsInconclusiveAndTheGateCannotPass()
    {
        var setup = MarketBriefQuality.Parse(MarketBriefQuality.SetupJson.Replace("\"calibration\": { \"Consistency\": \"consistency.calibration.json\" },", "", StringComparison.Ordinal));
        var gateway = Gateway(("compose", [Draft(Cited), Draft(Cited), Draft(Cited)]));

        var (result, deployment, _) = await Run(setup, gateway);

        Assert.Contains(deployment.Warnings, warning => warning.Contains("needs a calibration record for 'Consistency'", StringComparison.Ordinal));
        Assert.False(result.Completed);
        var consistency = result.State!.VerdictOf("compose", 1, "Consistency")!;
        Assert.Equal(QualityOutcomes.Inconclusive, consistency.Outcome);
        Assert.Contains("no calibration record", consistency.Rationale, StringComparison.Ordinal);
        Assert.Empty(gateway.JudgeCalls);
    }

    [Fact]
    public async Task CalibrationCannotBeReusedWhenTheDecisionRuleChanges()
    {
        var source = File.ReadAllText(MarketBriefPath()).Replace(
            "Consistency(subject, findings) >= 0.8", "Consistency(subject, findings) >= 0.9", StringComparison.Ordinal);
        var gateway = Gateway(("compose", [Draft(Cited), Draft(Cited), Draft(Cited)]));
        var (result, deployment, _) = await Run(MarketBriefQuality.Setup, gateway, source);

        Assert.False(result.Completed);
        Assert.Contains(deployment.Warnings, warning => warning.Contains("different rubric or decision rule", StringComparison.Ordinal));
        Assert.Equal(QualityOutcomes.Inconclusive, result.State!.VerdictOf("compose", 1, "Consistency")!.Outcome);
        Assert.Empty(gateway.JudgeCalls);
    }

    [Fact]
    public async Task AnUncalibratedOfferingCannotStandInForTheMandatoryJudge()
    {
        var setup = MarketBriefQuality.Parse(MarketBriefQuality.SetupJson.Replace(
            "\"judge-1\":", "\"substitute\":", StringComparison.Ordinal));
        var gateway = Gateway(("compose", [Draft(Cited), Draft(Cited), Draft(Cited)]));
        var (result, _, _) = await Run(setup, gateway);

        Assert.False(result.Completed);
        var verdict = result.State!.VerdictOf("compose", 1, "Consistency")!;
        Assert.Equal(QualityOutcomes.Inconclusive, verdict.Outcome);
        Assert.Contains("calibrated offering ('judge-1')", verdict.Rationale, StringComparison.Ordinal);
        Assert.Empty(gateway.JudgeCalls);
    }

    [Fact]
    public async Task AnUnknownModelFamilyMakesTheModelCriterionInconclusive()
    {
        var setup = MarketBriefQuality.Parse(MarketBriefQuality.SetupJson.Replace(
            "\"pinned-1\": { \"modelFamily\": \"acme\", \"tier\": \"standard\", \"contextWindow\": 200000 },", "", StringComparison.Ordinal));
        var gateway = Gateway(("compose", [Draft(Cited), Draft(Cited), Draft(Cited)]));

        var (result, _, _) = await Run(setup, gateway);

        Assert.False(result.Completed);
        Assert.Contains("is not known", result.State!.VerdictOf("compose", 1, "Consistency")!.Rationale, StringComparison.Ordinal);
        Assert.Empty(gateway.JudgeCalls);
    }

    [Fact]
    public async Task AnAnswerWithLowConfidenceIsAskedAgainOnce()
    {
        var gateway = Gateway(
            ("compose", [Draft(Cited)]),
            ("compose#gate:Consistency:1", [Text("""{"score": 0.9, "confidence": 0.2, "rationale": "Unsure."}"""), Text(MarketBriefQuality.JudgeAnswer)]));

        var (result, _, _) = await Run(MarketBriefQuality.Setup, gateway);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([1, 2], result.State!.ModelCalls.Where(call => call.WorkItemName == "compose#gate:Consistency:1").Select(call => call.Turn).ToArray());
        Assert.Equal(0.9m, result.State.VerdictOf("compose", 1, "Consistency")!.Confidence);
    }

    [Fact]
    public async Task AnUnboundEvaluatorIsReportedAndItsCriterionIsInconclusive()
    {
        var setup = MarketBriefQuality.Parse(MarketBriefQuality.SetupJson.Replace("\"CitationCoverage\": { \"builtin\": \"citation-coverage\" },", "", StringComparison.Ordinal));
        var gateway = Gateway(("compose", [Draft(Cited), Draft(Cited), Draft(Cited)]));

        var (result, deployment, _) = await Run(setup, gateway);

        Assert.Contains(deployment.Warnings, warning => warning.Contains("evaluator 'CitationCoverage' is not bound to a built-in", StringComparison.Ordinal));
        Assert.False(result.Completed);
        Assert.Equal(QualityOutcomes.Inconclusive, result.State!.VerdictOf("compose", 1, "CitationCoverage")!.Outcome);
    }

    [Fact]
    public void RemediationStepsThatDoNotRunAreReported()
    {
        var deployment = Compile(MarketBriefQuality.Setup);

        Assert.Contains("quality gate 'BriefAcceptance' of work item 'compose': remediation step 'escalate model' is not run yet", deployment.Warnings);
        Assert.Contains("quality gate 'BriefAcceptance' of work item 'compose': remediation step 'request waiver from editor' is skipped; waivers are deferred", deployment.Warnings);
        Assert.Equal(2, deployment.Gates["compose"].MaxRevisions);
    }

    private static IReadOnlyDictionary<string, JsonElement> Settings(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());

    private const string FindingsAsRead = "[findings]\n# topic\nEU payments\n\n# claims\n# id\n[c1]\n\n# statement\nTwo sources report the EU payment rules.";

    private static TurnResponse Text(string text) => new(string.Empty, text, []);

    private static TurnResponse Draft(string section) => Text(TypedAnswers.Brief(section));

    private static Recorder Gateway(params (string WorkItem, TurnResponse[] Turns)[] scripts)
    {
        var all = scripts.ToDictionary(script => script.WorkItem, script => (IEnumerable<TurnResponse>)script.Turns, StringComparer.Ordinal);
        all.TryAdd("gather", [Text(Found)]);
        return new Recorder(new ScriptedTurnGateway(all));
    }

    private static Deployment Compile(QualitySetup setup, string? source = null)
    {
        var compiled = Deployment.Compile(source ?? File.ReadAllText(MarketBriefPath()), Tenant, Host, callers: [], setup);
        Assert.True(compiled.Error is null, compiled.Error);
        return compiled.Deployment!;
    }

    private static async Task<(LocalRunResult Result, Deployment Deployment, InMemoryExecutionStore Store)> Run(
        QualitySetup setup, IInferenceGateway gateway, string? source = null, string input = "EU payments")
    {
        var deployment = Compile(setup, source);
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("exec-gate"), new CorrelationId("corr"), deployment.PlanWith("pinned-1", reserveUsd: 1m), input);
        return (result, deployment, store);
    }

    private static string MarketBriefPath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol");
    }

    /// <summary>A scripted gateway that also keeps the plain producer and judge requests.</summary>
    private sealed class Recorder(ScriptedTurnGateway inner) : IInferenceGateway
    {
        private readonly List<InferenceRequest> _plain = [];

        public IReadOnlyList<InferenceRequest> Plain
        {
            get
            {
                lock (_plain)
                {
                    return _plain.ToArray();
                }
            }
        }

        public IEnumerable<InferenceRequest> JudgeCalls => Plain.Where(request => MarketBriefQuality.IsJudgeCall(request.WorkItemName));

        public IReadOnlyList<TurnRequest> Turns => inner.Requests;

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            lock (_plain)
            {
                _plain.Add(request);
            }

            return inner.CompleteAsync(request, cancellationToken);
        }

        public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default) =>
            inner.CompleteTurnAsync(request, cancellationToken);
    }
}
