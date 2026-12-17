using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>Agent-proposed work splits (ADR-0043; DevWeave AOS-REQ-AGENT-WORK-SPLITS AC-1 to AC-3).</summary>
public class SplitTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Editor = new(new PrincipalId("Editor"), CommandOrigin.Agent);
    private static readonly ExecutionId Execution = new("exec-split");

    [Fact]
    public async Task AnAgentAllowedToDepthOneHasItsSplitAdmitted()
    {
        var (pipeline, store) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);

        var split = await pipeline.SubmitAsync(Split("split", open.Revision, "compose",
            [new SplitItemProposal("outline", "List the points."), new SplitItemProposal("draft", "Write it.", ["outline"])]));

        Assert.True(split.Accepted, split.Message);
        var items = split.State!.SplitItemsOf("compose");
        Assert.Equal(["compose/outline", "compose/draft"], items.Select(item => item.WorkItemName).ToArray());
        Assert.All(items, item =>
        {
            Assert.Equal(1, item.Depth);
            Assert.Equal("Writer", item.Agent);
        });
        Assert.Equal(["compose/outline"], items[1].After);
        Assert.Equal(EventTypes.WorkItemSplit, (await store.ExecutionEventsAsync(Execution)).Last().Type);
    }

    [Fact]
    public async Task ASplitDeeperThanAllowedIsRefusedAndItsReasonIsRecorded()
    {
        var (pipeline, store) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);
        var first = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", [new SplitItemProposal("outline", "List the points.")]));
        var child = await pipeline.SubmitAsync(Begin("begin-outline", first.State!.Revision, "compose/outline"));

        var deeper = await pipeline.SubmitAsync(Split("split-deeper", child.State!.Revision, "compose/outline", [new SplitItemProposal("point", "One point.")]));

        Assert.False(deeper.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, deeper.DecidingStage);
        Assert.Equal("split-too-deep", deeper.Rule);
        var recorded = (await store.ExecutionEventsAsync(Execution)).Last();
        Assert.Equal(EventTypes.CommandRejected, recorded.Type);
        Assert.Contains("split-too-deep", recorded.PayloadJson);
    }

    [Fact]
    public async Task AnAgentAllowedToDepthTwoMaySplitASplitItem()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 2);
        var open = await Opened(pipeline);
        var first = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", [new SplitItemProposal("outline", "List the points.")]));
        var child = await pipeline.SubmitAsync(Begin("begin-outline", first.State!.Revision, "compose/outline"));

        var deeper = await pipeline.SubmitAsync(Split("split-deeper", child.State!.Revision, "compose/outline", [new SplitItemProposal("point", "One point.")]));

        Assert.True(deeper.Accepted, deeper.Message);
        Assert.Equal(2, deeper.State!.DepthOf("compose/outline/point"));
    }

    [Theory]
    [InlineData(true, "autonomy-deny")]
    [InlineData(false, "default-deny")]
    public async Task AnAgentWhoseAutonomyDoesNotAllowSplittingGetsNoSplit(bool denied, string rule)
    {
        var (pipeline, _) = Harness(denied ? AutonomyVerdict.Deny : null, depth: null);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", [new SplitItemProposal("outline", "List the points.")]));

        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, refused.DecidingStage);
        Assert.Equal(rule, refused.Rule);
    }

    [Fact]
    public async Task AnAllowWithoutADepthAllowsNoSplit()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: null);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", [new SplitItemProposal("outline", "List the points.")]));

        Assert.False(refused.Accepted);
        Assert.Equal("split-too-deep", refused.Rule);
    }

    [Fact]
    public async Task OnlyTheAgentWorkingOnTheItemMaySplitIt()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", [new SplitItemProposal("outline", "List the points.")], Editor));

        Assert.False(refused.Accepted);
        Assert.Equal("split-not-assignee", refused.Rule);
    }

    [Fact]
    public async Task ASplitNeedsItsParentsStepToBeOpen()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Split("split", open.Revision, "review", [new SplitItemProposal("outline", "List the points.")]));

        Assert.False(refused.Accepted);
        Assert.Equal("parent-not-open", refused.Rule);
    }

    [Theory]
    [InlineData("cycle", "split-cycle")]
    [InlineData("unknown", "split-unknown-dependency")]
    [InlineData("duplicate", "split-duplicate")]
    [InlineData("slash", "split-item-name")]
    [InlineData("empty", "split-empty")]
    public async Task AMalformedSplitIsRefused(string shape, string rule)
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);
        IReadOnlyList<SplitItemProposal> items = shape switch
        {
            "cycle" => [new SplitItemProposal("a", "A.", ["b"]), new SplitItemProposal("b", "B.", ["a"])],
            "unknown" => [new SplitItemProposal("a", "A.", ["elsewhere"])],
            "duplicate" => [new SplitItemProposal("a", "A."), new SplitItemProposal("a", "Again.")],
            "slash" => [new SplitItemProposal("a/b", "A.")],
            _ => [],
        };

        var refused = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", items));

        Assert.False(refused.Accepted);
        Assert.Equal(rule, refused.Rule);
    }

    [Fact]
    public async Task ASplitLargerThanTheCatalogAllowsIsRefused()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1, new SplitLimits(MaxItemsPerSplit: 1));
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Split("split", open.Revision, "compose",
            [new SplitItemProposal("outline", "List the points."), new SplitItemProposal("draft", "Write it.")]));

        Assert.False(refused.Accepted);
        Assert.Equal("split-limit", refused.Rule);
    }

    [Fact]
    public async Task TheExecutionCannotCompleteWhileASplitItemHasNotRun()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);
        var split = await pipeline.SubmitAsync(Split("split", open.Revision, "compose", [new SplitItemProposal("outline", "List the points.")]));
        var begun = await pipeline.SubmitAsync(Command("call", split.State!.Revision, CommandTypes.BeginModelCall, Writer,
            new BeginModelCallPayload("compose", "pinned-1", "model:compose", Turn: 1)));
        var answered = await pipeline.SubmitAsync(Command("answer", begun.State!.Revision, CommandTypes.CompleteModelCall, Writer,
            new CompleteModelCallPayload("compose", "pinned-1", "a brief")));
        var published = await pipeline.SubmitAsync(Command("publish", answered.State!.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("compose", "Brief", "pinned-1", "a brief")));
        var closed = await pipeline.SubmitAsync(Command("close", published.State!.Revision, CommandTypes.CompleteStep, Host,
            new CompleteStepPayload("compose")));
        Assert.True(closed.Accepted, closed.Message);

        var refused = await pipeline.SubmitAsync(Command("complete", closed.State!.Revision, CommandTypes.CompleteExecution, Host,
            new CompleteExecutionPayload()));

        Assert.False(refused.Accepted);
        Assert.Equal("split-unfinished", refused.Rule);
    }

    [Fact]
    public async Task TheRuntimeRecordsASplitAnswerOncePerCall()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);

        var recorded = await pipeline.SubmitAsync(Answer("answer", open.Revision, BuiltInTools.Split, "tool:1:a"));
        var again = await pipeline.SubmitAsync(Answer("answer-again", recorded.State!.Revision, BuiltInTools.Split, "tool:1:a"));

        Assert.True(recorded.Accepted, recorded.Message);
        var journaled = recorded.State.CapabilityCallOf("compose", "tool:1:a")!;
        Assert.Equal(200, journaled.Status);
        Assert.Equal("Split admitted.", journaled.Body);
        Assert.False(again.Accepted);
        Assert.Equal("tool-answer-exists", again.Rule);
    }

    [Fact]
    public async Task OnlyBuiltInToolsHaveTheirAnswersRecordedByTheRuntime()
    {
        var (pipeline, _) = Harness(AutonomyVerdict.Allow, depth: 1);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Answer("answer", open.Revision, "web-search", "tool:1:a"));

        Assert.False(refused.Accepted);
        Assert.Equal("tool-not-recorded", refused.Rule);
    }

    private static CommandEnvelope Answer(string key, long revision, string tool, string callKey) =>
        Command(key, revision, CommandTypes.RecordToolAnswer, Host, new RecordToolAnswerPayload("compose", tool, callKey, 200, "Split admitted."));

    private static CommandEnvelope Split(string key, long revision, string parent, IReadOnlyList<SplitItemProposal> items, Principal? issuer = null) =>
        Command(key, revision, CommandTypes.ProposeSplit, issuer ?? Writer, new ProposeSplitPayload(parent, items));

    private static CommandEnvelope Begin(string key, long revision, string workItem) =>
        Command(key, revision, CommandTypes.BeginStep, Host, new BeginStepPayload(workItem, 1, null, Writer.Id.Value));

    /// <summary>Starts the execution and opens the "compose" step for Writer.</summary>
    private static async Task<ExecutionState> Opened(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Command("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload("MarketBrief", "EU payments")));
        var opened = await pipeline.SubmitAsync(Begin("begin-compose", started.State!.Revision, "compose"));
        Assert.True(opened.Accepted, opened.Message);
        Assert.Equal("Writer", opened.State!.Steps.Single().Agent);
        return opened.State;
    }

    private static CommandEnvelope Command(string key, long? revision, string type, Principal issuer, CommandPayload payload) =>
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

    /// <summary>Writer and Editor may call and publish; their split rule is <paramref name="split"/> with <paramref name="depth"/>, or none.</summary>
    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness(AutonomyVerdict? split, int? depth, SplitLimits? limits = null)
    {
        var store = new InMemoryExecutionStore();
        var grants = new List<Grant>
        {
            new(Acme, Host.Id, AdmissionActions.StartExecution),
            new(Acme, Host.Id, AdmissionActions.RecordStep),
            new(Acme, Host.Id, AdmissionActions.CompleteExecution),
            new(Acme, Host.Id, AdmissionActions.FailExecution),
        };
        var autonomy = new List<AutonomyConstraint>();
        foreach (var agent in new[] { Writer.Id, Editor.Id })
        {
            grants.Add(new Grant(Acme, agent, AdmissionActions.ModelCall));
            grants.Add(new Grant(Acme, agent, AdmissionActions.PublishArtifact));
            grants.Add(new Grant(Acme, agent, AdmissionActions.WorkSplit));
            autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.ModelCall, AutonomyVerdict.Allow));
            autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow));
            if (split is { } verdict)
            {
                autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.WorkSplit, verdict, depth));
            }
        }

        var catalog = new AdmissionCatalog([Host.Id, Writer.Id, Editor.Id], grants, autonomy, splits: limits);
        return (new AdmissionPipeline(store, catalog), store);
    }
}
