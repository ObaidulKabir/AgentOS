using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

public class AssignmentSpendTests
{
    private static readonly PrincipalId Agent = new("analyst");
    private static readonly PrincipalId Other = new("editor");
    private static readonly TenantId Tenant = new("tenant");
    private static readonly ExecutionId Execution = new("run");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);

    [Fact]
    public void SmallestLimitWinsForTheAgentIndependentlyOfApplicationBudget()
    {
        var catalog = new AdmissionCatalog([Agent, Other], [], money: [new(20m)],
            assignmentSpend: [new(Agent, 3m), new(Agent, 2m), new(Other, 5m)]);

        Assert.Equal(ModelCallBudgetDecision.Reserve, catalog.ReserveMoney(1.25m, 0.76m));
        Assert.Equal(ModelCallBudgetDecision.Reserve, catalog.ReserveAssignmentSpend(Agent, 1.25m, 0.75m));
        Assert.Equal(ModelCallBudgetDecision.Exhausted, catalog.ReserveAssignmentSpend(Agent, 1.25m, 0.76m));
        Assert.Equal(ModelCallBudgetDecision.Reserve, catalog.ReserveAssignmentSpend(Other, 1.25m, 0.76m));
        Assert.Equal(ModelCallBudgetDecision.NoLimit, catalog.ReserveAssignmentSpend(new PrincipalId("unlimited"), 0m, null));
    }

    [Fact]
    public void UnreadableLimitOrReservationFailsClosed()
    {
        var catalog = new AdmissionCatalog([Agent, Other], [],
            assignmentSpend: [new(Agent, 2m), new(Agent, null), new(Other, 2m)]);

        Assert.Equal(ModelCallBudgetDecision.Unevaluable, catalog.ReserveAssignmentSpend(Agent, 0m, 0m));
        Assert.Equal(ModelCallBudgetDecision.Unevaluable, catalog.ReserveAssignmentSpend(Other, 0m, null));
        Assert.Equal(ModelCallBudgetDecision.Unevaluable, catalog.ReserveAssignmentSpend(Other, 0m, -1m));
    }

    [Fact]
    public void LimitsSurviveCatalogCustomization()
    {
        var catalog = new AdmissionCatalog([Agent, Other], [], assignmentSpend: [new(Agent, 0m), new(Other, null)])
            .WithCommands([])
            .WithExternalAgents([]);

        Assert.Equal(ModelCallBudgetDecision.Reserve, catalog.ReserveAssignmentSpend(Agent, 0m, 0m));
        Assert.Equal(ModelCallBudgetDecision.Exhausted, catalog.ReserveAssignmentSpend(Agent, 0m, 0.01m));
        Assert.Equal(ModelCallBudgetDecision.Unevaluable, catalog.ReserveAssignmentSpend(Other, 0m, 0m));
    }

    [Fact]
    public void AnOversizedReservationIsRefusedWithoutOverflow()
    {
        var catalog = new AdmissionCatalog([Agent], [], assignmentSpend: [new(Agent, decimal.MaxValue)]);

        Assert.Equal(ModelCallBudgetDecision.Exhausted, catalog.ReserveAssignmentSpend(Agent, 0.01m, decimal.MaxValue));
        Assert.Equal(ModelCallBudgetDecision.Exhausted, catalog.ReserveAssignmentSpend(Agent, decimal.MaxValue, 0.01m));
    }

    [Fact]
    public async Task SettledSpendStopsTheNextTurnEvenWithApplicationMoneyLeft()
    {
        var (pipeline, store, state) = await OpenAsync();
        var first = await pipeline.SubmitAsync(Begin(state, Agent, "one", 1.75m));
        Assert.True(first.Accepted, first.Message);
        Assert.Equal(Agent, Assert.Single(first.State!.ModelCalls).RequestedBy);

        // The system can settle the call, but the original caller still owns the spend.
        var settled = await pipeline.SubmitAsync(Command(first.State, Host, "complete", CommandTypes.CompleteModelCall,
            new CompleteModelCallPayload("brief", "pinned", "answer", 1.25m)));
        Assert.True(settled.Accepted, settled.Message);
        var next = Begin(settled.State!, Agent, "two", 0.76m, turn: 2);
        var rejected = await pipeline.SubmitAsync(next);

        Assert.Equal(AdmissionStage.Budget, rejected.DecidingStage);
        Assert.Equal("assignment-spend-exhausted", rejected.Rule);
        Assert.Contains(rejected.Trace, trace => trace.Rule == "money-reserved");
        Assert.True((await pipeline.SubmitAsync(next)).Duplicate);
        Assert.Single(rejected.State!.ModelCalls);
        Assert.Single(await store.ExecutionEventsAsync(Execution), e => e.Type == EventTypes.CommandRejected);

        var exact = await pipeline.SubmitAsync(Begin(rejected.State, Agent, "exact", 0.75m, turn: 2));
        Assert.True(exact.Accepted, exact.Message);
        Assert.Equal(2m, exact.State!.MoneyCommitted());
    }

    [Fact]
    public async Task AnAgentAndAWorkItemEachHaveTheirOwnSpend()
    {
        var (pipeline, _, state) = await OpenAsync();
        var first = await pipeline.SubmitAsync(Begin(state, Agent, "one", 2m));
        var settled = await pipeline.SubmitAsync(Command(first.State!, Host, "complete", CommandTypes.CompleteModelCall,
            new CompleteModelCallPayload("brief", "pinned", "answer")));
        var otherAgent = await pipeline.SubmitAsync(Begin(settled.State!, Other, "other-agent", 2m, turn: 2));
        Assert.True(otherAgent.Accepted, otherAgent.Message);
        var otherItem = await pipeline.SubmitAsync(Begin(otherAgent.State!, Agent, "other-item", 2m, item: "notes"));
        Assert.True(otherItem.Accepted, otherItem.Message);
        Assert.Equal(6m, otherItem.State!.MoneyCommitted());
    }

    [Fact]
    public async Task AFailedReservationIsReplacedOnceAndAnUnknownActualKeepsTheReplacement()
    {
        var (pipeline, _, state) = await OpenAsync();
        var first = await pipeline.SubmitAsync(Begin(state, Agent, "primary", 2m));
        var failed = await pipeline.SubmitAsync(Command(first.State!, Host, "failure", CommandTypes.RecordModelCallFailure,
            new RecordModelCallFailurePayload("brief", "pinned", 1, "transport")));
        Assert.True(failed.Accepted, failed.Message);
        Assert.Equal(2m, failed.State!.MoneyCommitted());

        var fallback = await pipeline.SubmitAsync(Command(failed.State, new Principal(Agent, CommandOrigin.Agent), "fallback",
            CommandTypes.BeginModelCall, new BeginModelCallPayload("brief", "backup", "model:fallback", 1.8m, Turn: 2,
                FallbackFrom: "pinned", FallbackReason: "transport")));
        Assert.True(fallback.Accepted, fallback.Message);
        Assert.Equal(1.8m, fallback.State!.MoneyCommitted());
        var settled = await pipeline.SubmitAsync(Command(fallback.State, Host, "complete", CommandTypes.CompleteModelCall,
            new CompleteModelCallPayload("brief", "backup", "answer")));
        var blocked = await pipeline.SubmitAsync(Begin(settled.State!, Agent, "three", 0.21m, turn: 3));
        Assert.Equal("assignment-spend-exhausted", blocked.Rule);
    }

    [Fact]
    public void TheDearestCallLeavesOutAReplacedTurnAndIsUnknownWhenACostIs()
    {
        static ModelCallJournal Call(int turn, string? content, decimal? reserved, decimal? actual, int failed = 0, PrincipalId? by = null) =>
            new("brief", "pinned", "model:" + turn, content, ReservedUsd: reserved, ActualUsd: actual, FailedAttempts: failed, Turn: turn, RequestedBy: by ?? Agent);
        var state = new ExecutionState(Execution, Tenant, "app", ExecutionPhase.Running, 1, [],
            [Call(1, "a", 1m, 0.4m), Call(2, null, 0.9m, null, failed: 1), Call(3, "b", 0.6m, null), Call(4, "c", 2m, 1.9m, by: Other)], [], "topic");

        Assert.Equal((1.0m, 0.6m), state.AssignmentSpend("brief", Agent, 4));
        Assert.Equal((0m, 0m), state.AssignmentSpend("notes", Agent, 1));
        // Across the execution, only answered calls are compared: an open one has no cost yet.
        Assert.Equal((0.6m, 1.9m, 0m), (state.DearestModelCall(Agent), state.DearestModelCall(Other, "pinned"), state.DearestModelCall(Agent, "judge")));
        // The failed turn that a new one replaces gives its reservation back.
        var failed = state with { ModelCalls = [Call(1, null, 0.9m, null, failed: 1)] };
        Assert.Equal((0.9m, 0.9m, 0m), (failed.MoneyCommitted(), failed.MoneyCommitted("notes", 2), failed.MoneyCommitted("brief", 2)));
        Assert.Null((state with { ModelCalls = [.. state.ModelCalls, Call(5, "d", null, null)] }).AssignmentSpend("brief", Agent, 6));
    }

    [Fact]
    public async Task ConcurrentIntentAndRetryDoNotAddAnotherReservation()
    {
        var (pipeline, store, state) = await OpenAsync();
        var requests = new[] { Begin(state, Agent, "race-one", 2m), Begin(state, Agent, "race-two", 2m) };
        var results = await Task.WhenAll(requests.Select(request => pipeline.SubmitAsync(request)));
        var winner = Assert.Single(results, result => result.Accepted);
        var winningIndex = Array.IndexOf(results, winner);
        Assert.True((await pipeline.SubmitAsync(requests[winningIndex])).Duplicate);
        var paid = await pipeline.SubmitAsync(Command((await store.FindExecutionAsync(Execution))!, Host, "complete",
            CommandTypes.CompleteModelCall, new CompleteModelCallPayload("brief", "pinned", "answer", 2m)));

        var losingRequest = requests[1 - winningIndex];
        var blocked = await pipeline.SubmitAsync(losingRequest with
        {
            ExpectedRevision = paid.State!.Revision,
            Payload = ((BeginModelCallPayload)losingRequest.Payload) with { Turn = 2 },
        });
        Assert.Equal("assignment-spend-exhausted", blocked.Rule);
        Assert.Single(blocked.State!.ModelCalls);
        Assert.Single(await store.ExecutionEventsAsync(Execution), e => e.Type == EventTypes.ModelCallIntentRecorded);
    }

    [Fact]
    public async Task AnOverrunSettlesButTheNextReservationIsRefused()
    {
        var (pipeline, _, state) = await OpenAsync();
        var first = await pipeline.SubmitAsync(Begin(state, Agent, "one", 2m));
        var settled = await pipeline.SubmitAsync(Command(first.State!, Host, "complete", CommandTypes.CompleteModelCall,
            new CompleteModelCallPayload("brief", "pinned", "answer", 2.01m)));
        Assert.True(settled.Accepted, settled.Message);
        Assert.Equal(2.01m, Assert.Single(settled.State!.ModelCalls).ActualUsd);
        var blocked = await pipeline.SubmitAsync(Begin(settled.State, Agent, "two", 0m, turn: 2));
        Assert.Equal("assignment-spend-exhausted", blocked.Rule);
    }

    private static async Task<(AdmissionPipeline Pipeline, InMemoryExecutionStore Store, ExecutionState State)> OpenAsync()
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, new AdmissionCatalog(
            [Agent, Other, Host.Id],
            [new(Tenant, Agent, AdmissionActions.ModelCall), new(Tenant, Other, AdmissionActions.ModelCall),
                new(Tenant, Host.Id, AdmissionActions.ModelCall), new(Tenant, Host.Id, AdmissionActions.StartExecution)],
            [new(Agent, AdmissionActions.ModelCall, AutonomyVerdict.Allow), new(Other, AdmissionActions.ModelCall, AutonomyVerdict.Allow)],
            money: [new(20m)], assignmentSpend: [new(Agent, 2m), new(Other, 2m)]));
        var started = await pipeline.SubmitAsync(Command(null, Host, "start", CommandTypes.StartExecution, new StartExecutionPayload("app", "topic")));
        Assert.True(started.Accepted, started.Message);
        return (pipeline, store, started.State!);
    }

    private static CommandEnvelope Begin(ExecutionState state, PrincipalId agent, string key, decimal reserve, int turn = 1, string item = "brief") =>
        Command(state, new Principal(agent, CommandOrigin.Agent), key, CommandTypes.BeginModelCall, new BeginModelCallPayload(item, "pinned", "model:" + key, reserve, turn));

    private static CommandEnvelope Command(ExecutionState? state, Principal issuer, string key, string type, CommandPayload payload) =>
        new(new CommandId(key), key, type, 1, new SubjectRef(SubjectKinds.Execution, Execution.Value),
            state?.Revision, issuer, Tenant, Execution, new CorrelationId("corr"), null, payload);
}
