using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>What the outcome report says of a recorded execution (ADR-0063, points 4, 8 and 9). The judging scenarios test it over real runs.</summary>
public class OutcomeReportTests
{
    [Fact]
    public void EveryVersionThatFedTheOutcomeIsListedOnceNearestFirstWithItsReaders()
    {
        // plan feeds two readers, and the last item reads both of them and the plan.
        var state = Recorded(
            [Step("plan"), Step("rules", "plan"), Step("prices", "plan"), Step("aside", "plan"), Step("write", "rules", "prices", "plan")]);

        var report = OutcomeReport.Of(state);

        // "aside" fed nothing that became the outcome, so it is not listed.
        Assert.Equal(["rules: write", "prices: write", "plan: write, rules, prices"],
            report.FedBy.Select(source => $"{source.WorkItem}: {string.Join(", ", source.ReadBy)}"));
        Assert.All(report.FedBy, source => Assert.Equal((1, "hash-" + source.WorkItem), (source.Version, source.ContentHash)));
    }

    [Fact]
    public void AnExecutionWithoutAnOutcomeHasAReportThatSaysNotEvaluated()
    {
        var report = OutcomeReport.Of(Recorded([Step("write")]) with { Outcome = null });

        Assert.Equal(("Completed", "NotEvaluated", null, null), (report.Phase, report.Acceptance, report.Outcome, report.Cause));
        Assert.Empty(report.NotPassed);
        Assert.Empty(report.Criteria);
        Assert.Empty(report.FedBy);
    }

    [Fact]
    public void AnOutcomeThatWasNeverPublishedHasNoArtifact()
    {
        var report = OutcomeReport.Of(Recorded([Step("plan")]) with { Phase = ExecutionPhase.Failed });

        Assert.Equal(new DeclaredOutcome("answer", "write", "Answers", null), report.Outcome);
        Assert.Equal("NotEvaluated", report.Acceptance);
        Assert.Empty(report.FedBy);
    }

    [Fact]
    public void AVerdictOnAnOlderVersionIsNotReportedForTheCurrentOne()
    {
        var state = Recorded([Step("write")]);
        var old = new OutcomeVerdict(
            new ArtifactReference("write", 1, "hash-write"), "Answers", QualityOutcomes.Failed, ["Complete"],
            [new OutcomeCriterionResult("Complete", QualityOutcomes.Failed, true, 0.2m, ">=", 0.8m, 0.9m, "Half is missing.", ["part two"])]);
        var judged = state with { Phase = ExecutionPhase.Failed, OutcomeVerdicts = [old] };
        Assert.Equal("Rejected", OutcomeReport.Of(judged).Acceptance);

        var report = OutcomeReport.Of(judged with { Artifacts = [.. state.Artifacts, Published("write", 2)] });

        Assert.Equal((2, "NotEvaluated", null), (report.Outcome!.Artifact!.Version, report.Acceptance, report.Cause));
        Assert.Empty(report.Criteria);
        Assert.Empty(report.NotPassed);
    }

    [Fact]
    public void TheReportNamesNoCulpritAndProposesNoRepair()
    {
        var json = JsonSerializer.Serialize(OutcomeReport.Of(Recorded([Step("write")])), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // Naming a cause needs evidence that a repair changed the result (ADR-0063, point 9), so a new field here is a decision.
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(
            ["executionId", "revision", "phase", "acceptance", "outcome", "notPassed", "criteria", "fedBy", "cause"],
            parsed.RootElement.EnumerateObject().Select(property => property.Name));
    }

    private static StepJournal Step(string name, params string[] reads) =>
        new(name, 1, "Completed", reads.Select(read => new ArtifactReference(read, 1, "hash-" + read)).ToArray(), "Writer");

    private static PublishedArtifact Published(string workItem, int version) => new(workItem, "Text", "pinned-1", "text", version, "hash-" + workItem);

    private static ExecutionState Recorded(IReadOnlyList<StepJournal> steps) => new(
        new ExecutionId("exec"), new TenantId("local"), "App", ExecutionPhase.Completed, 9,
        steps.Select(step => Published(step.WorkItemName, 1)).ToArray(),
        [], steps, "the question", Outcome: new OutcomeDeclaration("answer", "write", "Answers"));
}
