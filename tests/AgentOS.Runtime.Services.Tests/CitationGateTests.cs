using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services.Tests;

public class CitationGateTests
{
    private const string Findings = "[c1] Two sources report the EU payment rules.\n[c2] The deadline is March.";
    private static readonly TenantId Tenant = new("acme");
    private static readonly Principal Runtime = new(new PrincipalId("runtime"), CommandOrigin.System);
    private static readonly PrincipalId Writer = new("Writer");

    [Fact]
    public void EverySentenceNeedsAValidCitation()
    {
        var result = CitationCheck.Evaluate("EU payments are regulated [c1]. The deadline is March [c2].", Findings);

        Assert.True(result.Passed);
        Assert.Empty(result.Uncited);
    }

    [Fact]
    public void AnUncitedSentenceFailsAndIsNamed()
    {
        var result = CitationCheck.Evaluate("EU payments are regulated [c1]. The deadline is March.", Findings);

        Assert.False(result.Passed);
        Assert.Equal(["The deadline is March."], result.Uncited);
    }

    [Fact]
    public void ACitationToAnIdTheFindingsDoNotDefineDoesNotCount()
    {
        var result = CitationCheck.Evaluate("EU payments are regulated [c9].", Findings);

        Assert.False(result.Passed);
    }

    [Fact]
    public void HeadingsAreNotFactualSentences()
    {
        var result = CitationCheck.Evaluate("# Brief\nEU payments are regulated [c1].", Findings);

        Assert.True(result.Passed);
    }

    [Fact]
    public void ADraftWithNoFactualSentenceFails()
    {
        Assert.False(CitationCheck.Evaluate("# Brief only a heading", Findings).Passed);
    }

    [Fact]
    public async Task AFailedDraftIsRevisedAndTheRevisedDraftIsPublished()
    {
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] =
            [
                Text("EU payments are regulated."),
                Text("EU payments are regulated [c1]."),
            ],
        });

        var (result, _) = await RunAsync(gateway);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal("EU payments are regulated [c1].", result.State!.Artifacts.Single(a => a.WorkItemName == "compose").Content);
        // Each draft was judged once, and the verdicts name the drafts they describe.
        Assert.False(result.State.VerdictOf("compose", 1, "citation")!.Passed);
        Assert.True(result.State.VerdictOf("compose", 2, "citation")!.Passed);
        // The revision request named the failed sentence, quoted as untrusted data.
        var revision = gateway.Requests[0].Messages.Last();
        Assert.Equal("user", revision.Role);
        Assert.Contains("<untrusted-data>", revision.Content, StringComparison.Ordinal);
        Assert.Contains("EU payments are regulated.", revision.Content, StringComparison.Ordinal);
        Assert.Contains("[c1]", revision.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADraftThatFailsAfterTheRevisionsFailsTheExecution()
    {
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] =
            [
                Text("EU payments are regulated."),
                Text("EU payments are regulated."),
                Text("EU payments are regulated."),
            ],
        });

        var (result, _) = await RunAsync(gateway);

        Assert.False(result.Completed);
        Assert.Contains("after 2 revisions", result.Failure, StringComparison.Ordinal);
        Assert.Equal(2, gateway.Requests.Count);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        // The third draft was judged before the step failed, so the failure has its evidence.
        Assert.Equal(3, result.State.Verdicts!.Count(verdict => verdict.WorkItemName == "compose" && !verdict.Passed));
        Assert.DoesNotContain(result.State.Artifacts, a => a.WorkItemName == "compose");
    }

    private static TurnResponse Text(string text) => new(string.Empty, text, []);

    private static async Task<(LocalRunResult Result, InMemoryExecutionStore Store)> RunAsync(ScriptedTurnGateway gateway)
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Runtime.Id, Writer],
            [
                new Grant(Tenant, Runtime.Id, AdmissionActions.StartExecution),
                new Grant(Tenant, Runtime.Id, AdmissionActions.RecordStep),
                new Grant(Tenant, Runtime.Id, AdmissionActions.FailExecution),
                new Grant(Tenant, Writer, AdmissionActions.ModelCall),
                new Grant(Tenant, Writer, AdmissionActions.PublishArtifact),
            ],
            [
                new AutonomyConstraint(Writer, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(Writer, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            ]);
        var loop = new StandardLoop(new AdmissionPipeline(store, catalog), gateway);
        var step = new WorkStep("MarketBrief", "compose", Writer.Value, "Write a brief.", Findings, "Brief", "pinned-1", Gated: true);

        var result = await loop.RunAsync(Tenant, Runtime, new ExecutionId("exec-gate"), new CorrelationId("corr"), step);
        return (result, store);
    }
}
