using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Runtime.Services;

namespace AgentOS.Persistence.Tests;

public class PostgresExecutionStoreTests
{
    private static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("AGENTOS_POSTGRES")
        ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=agentos;Database=agentos_spike";

    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);

    public PostgresExecutionStoreTests() => PostgresExecutionStore.RecreateSchema(ConnectionString);

    [Fact]
    public void OpenReadsADatabaseThatAlreadyHasTheSchema()
    {
        using var store = PostgresExecutionStore.Open(ConnectionString);
        var started = Pipeline(store).Submit(Start(new ExecutionId("exec-open")));
        Assert.True(started.Accepted);
        Assert.Equal(1, started.State!.Revision);
    }

    [Fact]
    public void ACommittedStartIsStillThereAfterTheStoreIsReopened()
    {
        var execution = new ExecutionId("exec-restart");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var started = Pipeline(store).Submit(Start(execution));
            Assert.True(started.Accepted);
            Assert.Equal(1, started.State!.Revision);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = reopened.FindExecution(execution);
        Assert.NotNull(state);
        Assert.Equal(Acme, state.Tenant);
        Assert.Equal("summarize", state.ApplicationName);
        Assert.Equal(ExecutionPhase.Running, state.Phase);
        Assert.Equal(1, state.Revision);
        var events = reopened.ExecutionEvents(execution);
        var startedEvent = Assert.Single(events);
        Assert.Equal(EventTypes.ExecutionStarted, startedEvent.Type);
        Assert.Equal(1, startedEvent.Sequence);
    }

    [Fact]
    public void ReplayingTheIdempotencyKeyDoesNotAppendAnotherEvent()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var pipeline = Pipeline(store);
        var execution = new ExecutionId("exec-replay");

        Assert.True(pipeline.Submit(Start(execution)).Accepted);
        var replay = pipeline.Submit(Start(execution));

        Assert.True(replay.Accepted);
        Assert.True(replay.Duplicate);
        Assert.Equal(1, replay.State!.Revision);
        Assert.Single(store.ExecutionEvents(execution));
    }

    [Fact]
    public void AJournaledResponseSurvivesReopeningAndIsNotCalledAgain()
    {
        var execution = new ExecutionId("exec-journal");
        var step = new WorkStep("summarize", "summarize", "Summarizer", "You summarize.", "hello", "Text", "pinned-1");
        var firstGateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "the first summary" });
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var runner = new LocalWorkRunner(Pipeline(store), firstGateway) { BeforePublish = () => throw new InvalidOperationException("killed before publish") };
            var thrown = Assert.Throws<InvalidOperationException>(() => runner.Run(Acme, Operator, execution, new CorrelationId("corr-1"), step));
            Assert.Equal("killed before publish", thrown.Message);
        }

        Assert.Equal(1, firstGateway.CallCount);

        var secondGateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a different summary" });
        using var reopened = new PostgresExecutionStore(ConnectionString);
        var open = reopened.FindExecution(execution);
        Assert.NotNull(open);
        Assert.Empty(open.Artifacts);
        Assert.Equal("the first summary", Assert.Single(open.ModelCalls).Content);
        Assert.Null(Assert.Single(open.Steps).Outcome);

        var resumed = new LocalWorkRunner(Pipeline(reopened), secondGateway).Run(Acme, Operator, execution, new CorrelationId("corr-1"), step);

        Assert.True(resumed.Completed);
        Assert.Equal(0, secondGateway.CallCount);
        Assert.Equal("the first summary", resumed.Inference!.Content);
        var finished = reopened.FindExecution(execution);
        Assert.NotNull(finished);
        Assert.Equal("the first summary", Assert.Single(finished.Artifacts).Content);
        Assert.Equal("completed", Assert.Single(finished.Steps).Outcome);
        Assert.Equal(
            [
                EventTypes.ExecutionStarted,
                EventTypes.StepStarted,
                EventTypes.ModelCallIntentRecorded,
                EventTypes.ModelCallCompleted,
                EventTypes.ArtifactPublished,
                EventTypes.StepCompleted,
            ],
            reopened.ExecutionEvents(execution).Select(e => e.Type).ToArray());
    }

    [Fact]
    public void AStaleEpochWritesNothing()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var execution = new ExecutionId("exec-stale");
        store.AdvanceEpoch();

        var outcome = store.Commit(1, new CreateExecutionCommit(
            Acme,
            execution,
            new IdempotencyRecord(Acme, "start:stale", true, AdmissionStage.Apply, "applied", null, "Admitted."),
            new PendingEvent(
                new EventId("evt-1"),
                EventTypes.ExecutionStarted,
                1,
                new SubjectRef(SubjectKinds.Execution, execution.Value),
                Operator,
                new CorrelationId("corr-1"),
                "cmd-1",
                """{"applicationName":"summarize"}""",
                DateTimeOffset.UnixEpoch),
            "summarize"));

        Assert.Equal(CommitOutcomeKind.StaleEpoch, outcome.Kind);
        Assert.Null(store.FindExecution(execution));
        Assert.Empty(store.ExecutionEvents(execution));
        Assert.Null(store.FindIdempotency(Acme, "start:stale"));
    }

    [Fact]
    public void AnotherTenantStartingTheSameIdDoesNotTouchTheOwnerStream()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var pipeline = Pipeline(store);
        var execution = new ExecutionId("exec-hidden");
        Assert.True(pipeline.Submit(Start(execution)).Accepted);

        var taken = pipeline.Submit(Start(execution, Other, "other-key"));

        Assert.False(taken.Accepted);
        Assert.Equal("execution-exists", taken.Rule);
        Assert.Null(taken.State);
        Assert.Equal(1, store.FindExecution(execution)!.Revision);
        Assert.Single(store.ExecutionEvents(execution));
        Assert.Single(store.TenantRejections(Other));
        Assert.Empty(store.TenantRejections(Acme));
    }

    private static AdmissionPipeline Pipeline(PostgresExecutionStore store) => new(store, new AdmissionCatalog(
        [Operator.Id, new PrincipalId("Summarizer")],
        [
            new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
            new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
            new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
            new Grant(Acme, new PrincipalId("Summarizer"), AdmissionActions.ModelCall),
            new Grant(Acme, new PrincipalId("Summarizer"), AdmissionActions.PublishArtifact),
            new Grant(Other, Operator.Id, AdmissionActions.StartExecution),
        ],
        [
            new AutonomyConstraint(new PrincipalId("Summarizer"), "call", AutonomyVerdict.Allow),
            new AutonomyConstraint(new PrincipalId("Summarizer"), "publish", AutonomyVerdict.Allow),
        ]));

    private static CommandEnvelope Start(ExecutionId execution, TenantId? tenant = null, string key = "start:once") => new(
        new CommandId("cmd-start"),
        key,
        CommandTypes.StartExecution,
        1,
        new SubjectRef(SubjectKinds.Execution, execution.Value),
        null,
        Operator,
        tenant ?? Acme,
        execution,
        new CorrelationId("corr-1"),
        null,
        new StartExecutionPayload("summarize"));
}
