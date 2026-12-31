using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>Agent delegation of an open work item (ADR-0051; AC-1 to AC-6).</summary>
public class DelegationTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Editor = new(new PrincipalId("Editor"), CommandOrigin.Agent);
    private static readonly ExecutionId Execution = new("exec-delegate");

    [Fact]
    public async Task AnAgentAllowedToDelegateHandsOverOnlyWhenTheDelegateAccepts()
    {
        var (pipeline, store) = Harness();
        var open = await Opened(pipeline);

        var proposed = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        Assert.True(proposed.Accepted, proposed.Message);
        var link = Assert.Single(proposed.State!.Delegations!);
        Assert.Equal(DelegationStatus.Proposed, link.Status);
        Assert.Equal("Writer", proposed.State.Steps.Single().Agent);
        Assert.Equal(EventTypes.DelegationProposed, (await store.ExecutionEventsAsync(Execution)).Last().Type);

        var accepted = await pipeline.SubmitAsync(Accepting("accept", proposed.State.Revision, "compose", Editor));

        Assert.True(accepted.Accepted, accepted.Message);
        Assert.Equal(DelegationStatus.Accepted, accepted.State!.Delegations!.Single().Status);
        Assert.Equal("Editor", accepted.State.Steps.Single().Agent);
        Assert.Equal(EventTypes.DelegationAccepted, (await store.ExecutionEventsAsync(Execution)).Last().Type);
    }

    [Theory]
    [InlineData(AutonomyVerdict.Deny, 1)]
    [InlineData(AutonomyVerdict.Allow, null)]
    [InlineData(null, null)]
    public async Task WithoutAnAllowedDepthDelegationIsRefusedAtTheAutonomyStage(AutonomyVerdict? verdict, int? depth)
    {
        var (pipeline, store) = Harness(writerDelegate: verdict, writerDepth: depth);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, refused.DecidingStage);
        Assert.Equal("delegate-denied", refused.Rule);
        Assert.Empty((await store.FindExecutionAsync(Execution, CancellationToken.None))!.Delegations ?? []);
        var events = await store.ExecutionEventsAsync(Execution);
        Assert.DoesNotContain(events, recorded => recorded.Type == EventTypes.DelegationProposed);
        var rejection = Assert.Single(events, recorded => recorded.Type == EventTypes.CommandRejected);
        using var payload = System.Text.Json.JsonDocument.Parse(rejection.PayloadJson);
        Assert.Equal("Autonomy", payload.RootElement.GetProperty("stage").GetString());
        Assert.Equal("delegate-denied", payload.RootElement.GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ADelegateeOutsideTheSpaceIsRefusedAndNothingIsRecorded()
    {
        var (pipeline, store) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Reviewer"));

        Assert.False(refused.Accepted);
        Assert.Equal("delegate-outside-space", refused.Rule);
        Assert.Empty((await store.FindExecutionAsync(Execution, CancellationToken.None))!.Delegations ?? []);
        Assert.DoesNotContain((await store.ExecutionEventsAsync(Execution)).Select(recorded => recorded.Type), type => type == EventTypes.DelegationProposed);
    }

    [Fact]
    public async Task ADelegateeWithAGrantTheDelegatorLacksIsRefused()
    {
        var (pipeline, _) = Harness(extraEditorGrant: new Grant(Acme, Editor.Id, AdmissionActions.CapabilityInvoke));
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        Assert.False(refused.Accepted);
        Assert.Equal("widens-authority", refused.Rule);
    }

    [Fact]
    public async Task ADelegateeWithAnActionTheDelegatorIsNotAllowedIsRefused()
    {
        var (pipeline, _) = Harness(extraEditorRule: new AutonomyConstraint(Editor.Id, AdmissionActions.CapabilityInvoke, AutonomyVerdict.Allow));
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        Assert.False(refused.Accepted);
        Assert.Equal("widens-authority", refused.Rule);
    }

    [Fact]
    public async Task ADelegateeWithADeeperDelegationDepthThanTheDelegatorIsRefused()
    {
        var (pipeline, _) = Harness(writerDepth: 1, editorDepth: 2);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        Assert.False(refused.Accepted);
        Assert.Equal("widens-authority", refused.Rule);
    }

    [Theory]
    [InlineData(2, 1, "delegate-too-deep")]
    [InlineData(2, 2, null)]
    public async Task AChainDeeperThanTheSmallestLimitAlongItIsRefused(int writerDepth, int editorDepth, string? rule)
    {
        var (pipeline, store) = Harness(writerDepth: writerDepth, editorDepth: editorDepth);
        var open = await Opened(pipeline);
        var proposed = await pipeline.SubmitAsync(Delegation("first", open.Revision, "compose", "Editor"));
        Assert.True(proposed.Accepted, proposed.Message);
        var accepted = await pipeline.SubmitAsync(Accepting("accept-first", proposed.State!.Revision, "compose", Editor));
        Assert.True(accepted.Accepted, accepted.Message);

        var back = await pipeline.SubmitAsync(Delegation("back", accepted.State!.Revision, "compose", "Writer", Editor));

        if (rule is null)
        {
            Assert.True(back.Accepted, back.Message);
            var returned = await pipeline.SubmitAsync(Accepting("accept-back", back.State!.Revision, "compose", Writer));
            Assert.True(returned.Accepted, returned.Message);
            Assert.Equal("Writer", returned.State!.Steps.Single().Agent);
        }
        else
        {
            Assert.False(back.Accepted);
            Assert.Equal(rule, back.Rule);
            var recorded = (await store.ExecutionEventsAsync(Execution)).Last();
            Assert.Equal(EventTypes.CommandRejected, recorded.Type);
            Assert.Contains(rule, recorded.PayloadJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnAcceptanceRetriedAfterTheHostStoppedIsNotRecordedTwice()
    {
        var (pipeline, store) = Harness();
        var open = await Opened(pipeline);
        var proposed = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));
        var accepted = await pipeline.SubmitAsync(Accepting("accept", proposed.State!.Revision, "compose", Editor));
        Assert.True(accepted.Accepted, accepted.Message);

        // The host stopped after the commit and sends the same command again under the same key.
        var retried = await pipeline.SubmitAsync(Accepting("accept", proposed.State.Revision, "compose", Editor));

        Assert.True(retried.Accepted);
        Assert.True(retried.Duplicate);

        // A fresh key at the current revision finds nothing awaiting acceptance.
        var again = await pipeline.SubmitAsync(Accepting("accept-again", accepted.State!.Revision, "compose", Editor));

        Assert.False(again.Accepted);
        Assert.Equal("delegation-not-proposed", again.Rule);
        Assert.Single(await store.ExecutionEventsAsync(Execution), recorded => recorded.Type == EventTypes.DelegationAccepted);
    }

    [Fact]
    public async Task OnlyTheAgentWorkingOnTheItemMayDelegateIt()
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Writer", Editor));

        Assert.False(refused.Accepted);
        Assert.Equal("delegate-not-assignee", refused.Rule);
    }

    [Fact]
    public async Task OnlyTheNamedDelegateMayAcceptAProposal()
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);
        var proposed = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        var refused = await pipeline.SubmitAsync(Accepting("accept-by-writer", proposed.State!.Revision, "compose", Writer));

        Assert.False(refused.Accepted);
        Assert.Equal("accept-not-delegatee", refused.Rule);
    }

    [Fact]
    public async Task AProposalBlocksAnotherDelegationOfTheSameItem()
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);
        var proposed = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Editor"));

        var second = await pipeline.SubmitAsync(Delegation("delegate-again", proposed.State!.Revision, "compose", "Editor"));

        Assert.False(second.Accepted);
        Assert.Equal("delegation-pending", second.Rule);
    }

    [Fact]
    public async Task AnAgentCannotDelegateAWorkItemToItself()
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation("delegate", open.Revision, "compose", "Writer"));

        Assert.False(refused.Accepted);
        Assert.Equal("delegate-to-self", refused.Rule);
    }

    [Fact]
    public async Task AHandoffMustNameAnArtifactThatWasPublished()
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(Delegation(
            "delegate", open.Revision, "compose", "Editor", handoff: [new ArtifactReference("compose", 1, "not-published")]));

        Assert.False(refused.Accepted);
        Assert.Equal("handoff-not-artifact", refused.Rule);
    }

    private static CommandEnvelope Delegation(
        string key, long revision, string workItem, string delegatee, Principal? issuer = null, IReadOnlyList<ArtifactReference>? handoff = null) =>
        Command(key, revision, CommandTypes.Delegate, issuer ?? Writer, new DelegatePayload(workItem, delegatee, handoff));

    private static CommandEnvelope Accepting(string key, long revision, string workItem, Principal issuer) =>
        Command(key, revision, CommandTypes.AcceptDelegation, issuer, new AcceptDelegationPayload(workItem));

    /// <summary>Starts the execution, defines the team space (Writer and Editor) and opens the "compose" step for Writer.</summary>
    private static async Task<ExecutionState> Opened(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Command("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload("MarketBrief", "EU payments")));
        var spaced = await pipeline.SubmitAsync(Command(
            "define-team", started.State!.Revision, CommandTypes.DefineSpace, Host, new DefineSpacePayload("Team", "directed", ["Writer", "Editor"])));
        Assert.True(spaced.Accepted, spaced.Message);
        var opened = await pipeline.SubmitAsync(Command(
            "begin-compose", spaced.State!.Revision, CommandTypes.BeginStep, Host, new BeginStepPayload("compose", 1, null, Writer.Id.Value)));
        Assert.True(opened.Accepted, opened.Message);
        return opened.State!;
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

    /// <summary>
    /// Writer and Editor may call, publish and delegate, and both belong to one space. Writer's and Editor's delegation depths are
    /// <paramref name="writerDepth"/> and <paramref name="editorDepth"/>; Writer's rule may be <paramref name="writerDelegate"/> or none.
    /// </summary>
    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness(
        AutonomyVerdict? writerDelegate = AutonomyVerdict.Allow,
        int? writerDepth = 1,
        int? editorDepth = 1,
        Grant? extraEditorGrant = null,
        AutonomyConstraint? extraEditorRule = null)
    {
        var store = new InMemoryExecutionStore();
        var grants = new List<Grant>
        {
            new(Acme, Host.Id, AdmissionActions.StartExecution),
            new(Acme, Host.Id, AdmissionActions.RecordStep),
            new(Acme, Host.Id, AdmissionActions.CompleteExecution),
            new(Acme, Host.Id, AdmissionActions.FailExecution),
            new(Acme, Host.Id, AdmissionActions.DefineSpace),
        };
        var autonomy = new List<AutonomyConstraint>();
        foreach (var agent in new[] { Writer.Id, Editor.Id })
        {
            grants.Add(new Grant(Acme, agent, AdmissionActions.ModelCall));
            grants.Add(new Grant(Acme, agent, AdmissionActions.PublishArtifact));
            grants.Add(new Grant(Acme, agent, AdmissionActions.Delegate));
            autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.ModelCall, AutonomyVerdict.Allow));
            autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow));
        }

        if (writerDelegate is { } verdict)
        {
            autonomy.Add(new AutonomyConstraint(Writer.Id, AdmissionActions.Delegate, verdict, writerDepth));
        }

        if (editorDepth is { } depth)
        {
            autonomy.Add(new AutonomyConstraint(Editor.Id, AdmissionActions.Delegate, AutonomyVerdict.Allow, depth));
        }

        if (extraEditorGrant is { } extra)
        {
            grants.Add(extra);
        }

        if (extraEditorRule is { } extraRule)
        {
            autonomy.Add(extraRule);
        }

        var catalog = new AdmissionCatalog([Host.Id, Writer.Id, Editor.Id], grants, autonomy);
        return (new AdmissionPipeline(store, catalog), store);
    }
}
