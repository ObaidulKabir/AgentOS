using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>Handing an open work item to an external agent (ADR-0055; AC-2, AC-3, AC-4, AC-9).</summary>
public class ExternalDelegationTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Editor = new(new PrincipalId("Editor"), CommandOrigin.Agent);
    private static readonly ExecutionId Execution = new("exec-external");
    private static readonly string CardHash = "sha256:" + new string('a', 64);
    private static readonly string OtherHash = "sha256:" + new string('b', 64);
    private static readonly DeclaredExternalAgent Translator = new("Translator", "translate", 0.40m, CardHash);

    [Fact]
    public async Task AnAllowedAgentHandsItsWorkItemToADeclaredAgentAndThePriceIsReserved()
    {
        var (pipeline, store) = Harness(moneyLimit: 1.00m);
        var open = await Opened(pipeline);

        var handed = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", CardHash));

        Assert.True(handed.Accepted, handed.Message);
        var delegation = Assert.Single(handed.State!.ExternalDelegations!);
        Assert.Equal(new ExternalDelegation("compose", "Writer", "Translator", "translate", CardHash, 0.40m, ExternalDelegationStatus.Requested), delegation);
        Assert.Equal(0.40m, handed.State.MoneyCommitted());
        Assert.Contains(handed.Trace, stage => stage.Stage == AdmissionStage.Budget && stage.Rule == "money-reserved");
        var recorded = (await store.ExecutionEventsAsync(Execution)).Last();
        Assert.Equal(EventTypes.ExternalDelegationRequested, recorded.Type);
        Assert.Contains("\"reservedUsd\":0.40", recorded.PayloadJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AutonomyVerdict.Deny)]
    [InlineData(null)]
    public async Task AnAgentWithoutAnAllowDelegateRuleIsRefusedAtTheAutonomyStage(AutonomyVerdict? verdict)
    {
        var (pipeline, store) = Harness(writerDelegate: verdict);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", CardHash));

        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, refused.DecidingStage);
        Assert.Equal("delegate-denied", refused.Rule);
        AssertNothingRecorded(await store.FindExecutionAsync(Execution, CancellationToken.None), await store.ExecutionEventsAsync(Execution));
    }

    [Fact]
    public async Task AnAgentTheAgentsFileDoesNotNameIsRefused()
    {
        var (pipeline, store) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Stranger", CardHash));

        Assert.False(refused.Accepted);
        Assert.Equal("external-agent-unknown", refused.Rule);
        Assert.Contains("Stranger", refused.Message, StringComparison.Ordinal);
        AssertNothingRecorded(await store.FindExecutionAsync(Execution, CancellationToken.None), await store.ExecutionEventsAsync(Execution));
    }

    [Fact]
    public async Task AChangedAgentCardIsRefusedNamingBothHashes()
    {
        var (pipeline, store) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", OtherHash));

        Assert.False(refused.Accepted);
        Assert.Equal("agent-card-changed", refused.Rule);
        Assert.Contains(CardHash, refused.Message, StringComparison.Ordinal);
        Assert.Contains(OtherHash, refused.Message, StringComparison.Ordinal);
        AssertNothingRecorded(await store.FindExecutionAsync(Execution, CancellationToken.None), await store.ExecutionEventsAsync(Execution));
    }

    [Fact]
    public async Task APriceThatWouldPassTheMoneyLimitIsRefusedAtTheBudgetStage()
    {
        var (pipeline, store) = Harness(moneyLimit: 0.30m);
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", CardHash));

        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Budget, refused.DecidingStage);
        Assert.Equal("money-exhausted", refused.Rule);
        AssertNothingRecorded(await store.FindExecutionAsync(Execution, CancellationToken.None), await store.ExecutionEventsAsync(Execution));
    }

    [Fact]
    public async Task TheReservationCountsAgainstTheNextDelegation()
    {
        var (pipeline, _) = Harness(moneyLimit: 0.60m);
        var open = await Opened(pipeline);
        var first = await pipeline.SubmitAsync(External("first", open.Revision, "compose", "Translator", CardHash));
        Assert.True(first.Accepted, first.Message);
        var second = await pipeline.SubmitAsync(Command(
            "begin-review", first.State!.Revision, CommandTypes.BeginStep, Host, new BeginStepPayload("review", 1, null, Writer.Id.Value)));
        Assert.True(second.Accepted, second.Message);

        var refused = await pipeline.SubmitAsync(External("second", second.State!.Revision, "review", "Translator", CardHash));

        Assert.False(refused.Accepted);
        Assert.Equal("money-exhausted", refused.Rule);
    }

    [Theory]
    [InlineData("Editor", "compose", "delegate-not-assignee")]
    [InlineData("Writer", "missing", "delegate-not-open")]
    public async Task OnlyTheAgentWorkingOnAnOpenItemMayHandItOver(string issuer, string item, string rule)
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(External("hand", open.Revision, item, "Translator", CardHash, issuer == "Editor" ? Editor : Writer));

        Assert.False(refused.Accepted);
        Assert.Equal(rule, refused.Rule);
    }

    [Fact]
    public async Task AWorkItemWithAnOpenExternalDelegationCannotBeHandedOverAgain()
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);
        var first = await pipeline.SubmitAsync(External("first", open.Revision, "compose", "Translator", CardHash));
        Assert.True(first.Accepted, first.Message);

        var again = await pipeline.SubmitAsync(External("again", first.State!.Revision, "compose", "Translator", CardHash));

        Assert.False(again.Accepted);
        Assert.Equal("external-delegation-open", again.Rule);
    }

    [Fact]
    public async Task ARetriedHandOverIsNotRecordedTwice()
    {
        var (pipeline, store) = Harness();
        var open = await Opened(pipeline);
        var first = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", CardHash));

        var retried = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", CardHash));

        Assert.True(retried.Accepted, retried.Message);
        Assert.True(retried.Duplicate);
        Assert.Single((await store.FindExecutionAsync(Execution, CancellationToken.None))!.ExternalDelegations!);
        Assert.Single(await store.ExecutionEventsAsync(Execution), recorded => recorded.Type == EventTypes.ExternalDelegationRequested);
    }

    [Theory]
    [InlineData("sha256:ABC")]
    [InlineData("md5:0123")]
    public async Task AMalformedCardHashIsRefusedBeforeAnyStateIsRead(string hash)
    {
        var (pipeline, _) = Harness();
        var open = await Opened(pipeline);

        var refused = await pipeline.SubmitAsync(External("hand", open.Revision, "compose", "Translator", hash));

        Assert.False(refused.Accepted);
        Assert.Equal("card-hash", refused.Rule);
    }

    private static void AssertNothingRecorded(ExecutionState? state, IReadOnlyList<EventEnvelope> events)
    {
        Assert.Empty(state!.ExternalDelegations ?? []);
        Assert.Equal(0m, state.MoneyCommitted());
        Assert.DoesNotContain(events.Select(recorded => recorded.Type), type => type == EventTypes.ExternalDelegationRequested);
    }

    private static async Task<ExecutionState> Opened(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Command("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload("MarketBrief", "EU payments")));
        Assert.True(started.Accepted, started.Message);
        var opened = await pipeline.SubmitAsync(Command(
            "begin-compose", started.State!.Revision, CommandTypes.BeginStep, Host, new BeginStepPayload("compose", 1, null, Writer.Id.Value)));
        Assert.True(opened.Accepted, opened.Message);
        return opened.State!;
    }

    private static CommandEnvelope External(string key, long revision, string item, string agent, string hash, Principal? issuer = null) =>
        Command(key, revision, CommandTypes.DelegateExternal, issuer ?? Writer, new DelegateExternalPayload(item, agent, hash));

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

    /// <summary>Writer and Editor may delegate; Writer's rule may be <paramref name="writerDelegate"/> or none. The deployment declares Translator.</summary>
    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness(AutonomyVerdict? writerDelegate = AutonomyVerdict.Allow, decimal? moneyLimit = null)
    {
        var store = new InMemoryExecutionStore();
        var grants = new List<Grant>
        {
            new(Acme, Host.Id, AdmissionActions.StartExecution),
            new(Acme, Host.Id, AdmissionActions.RecordStep),
        };
        var autonomy = new List<AutonomyConstraint>();
        foreach (var agent in new[] { Writer.Id, Editor.Id })
        {
            grants.Add(new Grant(Acme, agent, AdmissionActions.Delegate));
        }

        if (writerDelegate is { } verdict)
        {
            autonomy.Add(new AutonomyConstraint(Writer.Id, AdmissionActions.Delegate, verdict, 1));
        }

        autonomy.Add(new AutonomyConstraint(Editor.Id, AdmissionActions.Delegate, AutonomyVerdict.Allow, 1));
        var catalog = new AdmissionCatalog(
            [Host.Id, Writer.Id, Editor.Id], grants, autonomy,
            money: moneyLimit is { } limit ? [new MoneyBudgetRule(limit)] : null,
            externalAgents: [Translator]);
        return (new AdmissionPipeline(store, catalog), store);
    }
}
