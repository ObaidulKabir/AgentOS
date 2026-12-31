using AgentOS.Kernel.Access;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Runtime.Services;

namespace AgentOS.Persistence.Tests;

[Collection(PostgresCollection.Name)]
public class PostgresExecutionStoreTests : IAsyncLifetime
{
    private static readonly string ConnectionString = PostgresCollection.ConnectionString;

    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);

    public Task InitializeAsync() => PostgresExecutionStore.RecreateSchemaAsync(ConnectionString);

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task TheAccessRegistryIsStillThereAfterTheStoreIsReopened()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var expires = new DateTimeOffset(2027, 6, 30, 12, 0, 0, TimeSpan.FromHours(2));
        var admin = new PrincipalId("corp:admin");
        var crm = new PrincipalId("corp:crm");
        var records = new AccessRecords(
            [new AccessTenant(Acme, ["corp", "partner"])],
            [new AccessPrincipal(Acme, admin, PrincipalKind.Human), new AccessPrincipal(Acme, crm, PrincipalKind.Service)],
            [
                new Grant(Acme, admin, AccessActions.Grant),
                new Grant(Acme, admin, AdmissionActions.StartExecution, ResourcePattern.Application("MarketBrief"), expires.AddDays(1)),
                new Grant(Acme, crm, AdmissionActions.StartExecution, ResourcePattern.Application("MarketBrief"), expires, admin),
            ],
            [new RoleBinding(Acme, "MarketBrief", "editor", [admin], ["editors"])]);
        await using (var store = await PostgresAccessStore.OpenAsync(ConnectionString))
        {
            var registry = await AccessRegistry.OpenAsync(store);
            await registry.ApplyAsync(records, now);
            await registry.ApplyAsync(records, now);
        }

        await using var reopened = await PostgresAccessStore.OpenAsync(ConnectionString);
        var loaded = await reopened.LoadAsync();

        Assert.Equal(["corp", "partner"], Assert.Single(loaded.Tenants).Issuers);
        Assert.Equal(PrincipalKind.Service, loaded.Principals.Single(principal => principal.Id == crm).Kind);
        Assert.Equal(3, loaded.Grants.Count);
        var given = loaded.Grants.Single(grant => grant.Principal == crm);
        Assert.Equal(expires, given.Expires);
        Assert.Equal(admin, given.Grantor);
        Assert.Equal(ResourcePattern.Application("MarketBrief"), given.Resource);
        Assert.Null(loaded.Grants.Single(grant => grant.Action == AccessActions.Grant).Expires);
        var role = Assert.Single(loaded.Roles);
        Assert.Equal([admin], role.Principals);
        Assert.Equal(["editors"], role.Groups);
    }

    [Fact]
    public async Task ATimerDueWhileTheHostIsDownFiresOnceAfterItRestarts()
    {
        var host = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
        var catalog = new AdmissionCatalog(
            [host.Id],
            new[] { AdmissionActions.StartExecution, AdmissionActions.SetTimer, AdmissionActions.FireTimer, AdmissionActions.CancelExecution }
                .Select(action => new Grant(Acme, host.Id, action)).ToArray());
        var now = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var due = now.AddMinutes(30);
        async Task<AdmissionResult> Send(AdmissionPipeline pipeline, string execution, string type, CommandPayload payload) =>
            await pipeline.SubmitAsync(new CommandEnvelope(
                new CommandId(type + "-" + execution), type + ":" + execution, type, 1, new SubjectRef(SubjectKinds.Execution, execution),
                (await pipeline.FindExecutionAsync(new ExecutionId(execution)))?.Revision, host, Acme, new ExecutionId(execution), new CorrelationId("corr-" + execution), null, payload));

        using (var store = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var before = new AdmissionPipeline(store, catalog, new FixedClock(now));
            foreach (var execution in new[] { "late", "cancelled-timer", "finished", "later" })
            {
                Assert.True((await Send(before, execution, CommandTypes.StartExecution, new StartExecutionPayload("brief", "topic"))).Accepted);
                var set = await Send(before, execution, CommandTypes.SetTimer, new SetTimerPayload("deadline", TimerPurposes.Deadline, execution == "later" ? due.AddHours(2) : due));
                Assert.True(set.Accepted, set.Message);
            }

            Assert.True((await Send(before, "cancelled-timer", CommandTypes.CancelTimer, new CancelTimerPayload("deadline"))).Accepted);
            Assert.True((await Send(before, "finished", CommandTypes.CancelExecution, new CancelExecutionPayload("stop"))).Accepted);
        }

        // The host restarts an hour after the deadline, and so does a second one.
        using var reopened = await PostgresExecutionStore.OpenAsync(ConnectionString);
        using var second = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var fired = await Task.WhenAll(new[] { reopened, second }.Select(store =>
            new TimerService(new AdmissionPipeline(store, catalog, new FixedClock(due.AddHours(1))), store, Acme, "brief", host).FireDueAsync()));

        Assert.Equal(1, fired.Sum());
        var late = (await reopened.FindExecutionAsync(new ExecutionId("late")))!;
        Assert.Equal(ExecutionPhase.Failed, late.Phase);
        Assert.Equal(new DurableTimer("deadline", TimerPurposes.Deadline, due, TimerStatus.Fired), Assert.Single(late.Timers!));
        var events = await reopened.ExecutionEventsAsync(late.Id);
        Assert.Equal([EventTypes.ExecutionStarted, EventTypes.TimerSet, EventTypes.TimerFired, EventTypes.ExecutionFailed], events.Select(happened => happened.Type));
        Assert.Equal([1L, 2L, 3L, 4L], events.Select(happened => happened.Sequence));
        Assert.Equal((late.Revision, "corr-late"), (events[^1].Sequence, events[^1].CorrelationId.Value));
        foreach (var (execution, phase, status) in new[]
        {
            ("cancelled-timer", ExecutionPhase.Running, TimerStatus.Cancelled),
            ("finished", ExecutionPhase.Cancelled, TimerStatus.Set),
            ("later", ExecutionPhase.Running, TimerStatus.Set),
        })
        {
            var state = (await reopened.FindExecutionAsync(new ExecutionId(execution)))!;
            Assert.Equal((phase, status), (state.Phase, state.TimerNamed("deadline")!.Status));
        }
    }

    [Fact]
    public async Task MigratingAgainChangesNothingAndTheStoreIsReachable()
    {
        await PostgresExecutionStore.EnsureCurrentSchemaAsync(ConnectionString);
        var before = await TablesAsync();

        await PostgresExecutionStore.EnsureCurrentSchemaAsync(ConnectionString);

        Assert.Equal(before, await TablesAsync());
        using var store = new PostgresExecutionStore(ConnectionString);
        Assert.True(await store.IsReachableAsync(TimeSpan.FromSeconds(5)));
    }

    private static async Task<string> TablesAsync()
    {
        await using var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString);
        await using var command = dataSource.CreateCommand(
            "select string_agg(table_schema || '.' || table_name || ':' || column_name, ',' order by table_schema, table_name, column_name) from information_schema.columns where table_schema = 'kernel'");
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task OpenReadsADatabaseThatAlreadyHasTheSchema()
    {
        using var store = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var started = await Pipeline(store).SubmitAsync(Start(new ExecutionId("exec-open")));
        Assert.True(started.Accepted);
        Assert.Equal(1, started.State!.Revision);
    }

    [Fact]
    public async Task ACommittedStartIsStillThereAfterTheStoreIsReopened()
    {
        var execution = new ExecutionId("exec-restart");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var started = await Pipeline(store).SubmitAsync(Start(execution));
            Assert.True(started.Accepted);
            Assert.Equal(1, started.State!.Revision);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = await reopened.FindExecutionAsync(execution);
        Assert.NotNull(state);
        Assert.Equal(Acme, state.Tenant);
        Assert.Equal("summarize", state.ApplicationName);
        Assert.Equal(ExecutionPhase.Running, state.Phase);
        Assert.Equal(1, state.Revision);
        var events = await reopened.ExecutionEventsAsync(execution);
        var startedEvent = Assert.Single(events);
        Assert.Equal(EventTypes.ExecutionStarted, startedEvent.Type);
        Assert.Equal(1, startedEvent.Sequence);
    }

    [Fact]
    public async Task ReplayingTheIdempotencyKeyDoesNotAppendAnotherEvent()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var pipeline = Pipeline(store);
        var execution = new ExecutionId("exec-replay");

        Assert.True((await pipeline.SubmitAsync(Start(execution))).Accepted);
        var replay = await pipeline.SubmitAsync(Start(execution));

        Assert.True(replay.Accepted);
        Assert.True(replay.Duplicate);
        Assert.Equal(1, replay.State!.Revision);
        Assert.Single(await store.ExecutionEventsAsync(execution));
    }

    [Fact]
    public async Task FailedAttemptsSurviveReopeningAndStopTheCallAtTheLimit()
    {
        var execution = new ExecutionId("exec-failures");
        var step = new WorkStep("summarize", "summarize", "Summarizer", "You summarize.", "hello", "Text", "pinned-1");
        var noAnswer = new RecordedInferenceGateway(new Dictionary<string, string>());
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var first = await new LocalWorkRunner(Pipeline(store), noAnswer, maxFailedAttempts: 2)
                .RunAsync(Acme, Operator, execution, new CorrelationId("corr-1"), step);
            Assert.False(first.ModelCallGaveUp);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var counted = Assert.Single((await reopened.FindExecutionAsync(execution))!.ModelCalls);
        Assert.Equal(1, counted.FailedAttempts);
        Assert.Equal("No recording for offering 'pinned-1'.", counted.LastFailure);

        var second = await new LocalWorkRunner(Pipeline(reopened), noAnswer, maxFailedAttempts: 2)
            .RunAsync(Acme, Operator, execution, new CorrelationId("corr-1"), step);

        Assert.True(second.ModelCallGaveUp);
        Assert.Equal(2, Assert.Single((await reopened.FindExecutionAsync(execution))!.ModelCalls).FailedAttempts);
        Assert.Equal(2, (await reopened.ExecutionEventsAsync(execution)).Count(e => e.Type == EventTypes.ModelCallFailed));
    }

    [Fact]
    public async Task AJournaledResponseSurvivesReopeningAndIsNotCalledAgain()
    {
        var execution = new ExecutionId("exec-journal");
        var step = new WorkStep("summarize", "summarize", "Summarizer", "You summarize.", "hello", "Text", "pinned-1");
        var firstGateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "the first summary" });
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var runner = new LocalWorkRunner(Pipeline(store), firstGateway) { BeforePublish = () => throw new InvalidOperationException("killed before publish") };
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(Acme, Operator, execution, new CorrelationId("corr-1"), step));
            Assert.Equal("killed before publish", thrown.Message);
        }

        Assert.Equal(1, firstGateway.CallCount);

        var secondGateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a different summary" });
        using var reopened = new PostgresExecutionStore(ConnectionString);
        var open = await reopened.FindExecutionAsync(execution);
        Assert.NotNull(open);
        Assert.Empty(open.Artifacts);
        Assert.Equal("the first summary", Assert.Single(open.ModelCalls).Content);
        Assert.Null(Assert.Single(open.Steps).Outcome);

        var resumed = await new LocalWorkRunner(Pipeline(reopened), secondGateway).RunAsync(Acme, Operator, execution, new CorrelationId("corr-1"), step);

        Assert.True(resumed.Completed);
        Assert.Equal(0, secondGateway.CallCount);
        Assert.Equal("the first summary", resumed.Inference!.Content);
        var finished = await reopened.FindExecutionAsync(execution);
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
            (await reopened.ExecutionEventsAsync(execution)).Select(e => e.Type).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuestionSurvivesReopeningAndItsOutcomeResumesTheJournaledTurn(bool expires)
    {
        var execution = new ExecutionId("exec-question");
        var correlation = new CorrelationId("corr-question");
        var human = new Principal(new PrincipalId("reviewer"), CommandOrigin.Human);
        var intruder = new Principal(new PrincipalId("another-person"), CommandOrigin.Human);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var dueAt = now.AddMinutes(expires ? 30 : 60);
        var compiled = Deployment.Compile($$"""
            module demo.summarize
            capability Summarize(text: Text) -> Text { effects none }
            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                allow call
                allow publish
                allow ask by role editor{{(expires ? " within 30m" : "")}}
              }
            }
            application SummarizeOnce {
              requires role editor
              input text: Text
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """, Acme, Operator, callers: [human.Id, intruder.Id]);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        var deployment = compiled.Deployment!;
        await using var accessStore = await PostgresAccessStore.OpenAsync(ConnectionString);
        var registry = await AccessRegistry.OpenAsync(accessStore);
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["corp"])],
            [new AccessPrincipal(Acme, human.Id, PrincipalKind.Human), new AccessPrincipal(Acme, intruder.Id, PrincipalKind.Human)], [],
            [new RoleBinding(Acme, "SummarizeOnce", "editor", [human.Id], [])]), now);

        var plan = deployment.PlanWith("pinned-1");
        var firstGateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["summarize"] = [new("pinned-1", null, [new ToolCallRequest("q1", "ask_person",
                """{"question":"Which tone?", "choices":["formal","casual"]}""")])],
        });
        string questionId;
        using (var store = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var before = new AdmissionPipeline(store, deployment.Catalog.WithAccess(registry), new FixedClock(now));
            var pending = await new LocalWorkRunner(before, firstGateway).RunPlanAsync(Acme, Operator, execution, correlation, plan, "hello");
            Assert.True(pending.QuestionPending, pending.Failure);
            questionId = Assert.Single((await store.FindExecutionAsync(execution))!.Questions!).Id;
            Assert.Single(firstGateway.Requests);
            Assert.Empty(await store.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
        }

        using (var store = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var catalog = deployment.Catalog.WithAccess(await AccessRegistry.OpenAsync(accessStore));
            var after = new AdmissionPipeline(store, catalog, new FixedClock(expires ? dueAt : now));
            var state = (await after.FindExecutionAsync(execution))!;
            var question = Assert.Single(state.Questions!);
            Assert.Equal(questionId, question.Id);
            Assert.Equal("Which tone?", question.Text);
            Assert.Equal(["formal", "casual"], question.Choices);
            Assert.Equal("editor", question.Role);
            Assert.False(question.IsAnswered);
            Assert.Equal(new DurableTimer(question.DeadlineTimerName, TimerPurposes.QuestionExpiry, dueAt), Assert.Single(state.Timers!));
            var early = new TimerService(new AdmissionPipeline(store, catalog, new FixedClock(dueAt.AddMilliseconds(-1))),
                store, Acme, deployment.ApplicationName, Operator);
            Assert.Equal(0, await early.FireDueAsync());

            var command = new CommandEnvelope(new CommandId("answer-first"), "answer-first", CommandTypes.AnswerQuestion, 1,
                new SubjectRef(SubjectKinds.Execution, execution.Value), state.Revision, human, Acme, execution, correlation, null,
                new AnswerQuestionPayload(questionId, "formal please"));
            var refused = await after.SubmitAsync(command with
            {
                Id = new CommandId("answer-by-intruder"),
                IdempotencyKey = "answer-by-intruder",
                Issuer = intruder,
            });
            Assert.False(refused.Accepted);
            command = command with { ExpectedRevision = (await after.FindExecutionAsync(execution))!.Revision };

            var timer = new TimerService(new AdmissionPipeline(store, catalog, new FixedClock(dueAt)), store, Acme, deployment.ApplicationName, Operator);
            var answer = await after.SubmitAsync(command);
            if (expires)
            {
                Assert.False(answer.Accepted);
                Assert.Equal("question-expired", answer.Rule);
                Assert.Equal(1, await timer.FireDueAsync());
                Assert.Equal(0, await timer.FireDueAsync());
            }
            else
            {
                Assert.True(answer.Accepted, answer.Message);
                Assert.True((await after.SubmitAsync(command)).Accepted);
                Assert.Equal(0, await timer.FireDueAsync());
            }

            var resolved = (await after.FindExecutionAsync(execution))!;
            var second = await after.SubmitAsync(command with
            {
                Id = new CommandId("answer-second"), IdempotencyKey = "answer-second", ExpectedRevision = resolved.Revision,
                Payload = new AnswerQuestionPayload(questionId, "casual instead"),
            });
            Assert.False(second.Accepted);
            Assert.Equal(expires ? "question-expired" : "question-answered", second.Rule);
        }

        using var reopened = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var recovered = (await reopened.FindExecutionAsync(execution))!;
        var reloaded = recovered.QuestionNamed(questionId)!;
        Assert.Equal(expires ? null : "formal please", reloaded.Answer);
        Assert.Equal(expires ? null : human.Id.Value, reloaded.Answerer);
        Assert.Equal(expires ? TimerStatus.Fired : TimerStatus.Cancelled, recovered.TimerNamed(reloaded.DeadlineTimerName)!.Status);
        var ready = Assert.Single(await reopened.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
        Assert.Equal(execution, ready.ExecutionId);
        Assert.Equal(correlation, ready.CorrelationId);
        Assert.Equal("hello", ready.Input);
        await reopened.AcknowledgeQuestionResumeAsync(execution, ready.Revision - 1);
        Assert.Equal(ready, Assert.Single(await reopened.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10)));
        Assert.Empty(await reopened.PendingQuestionResumesAsync(Other, deployment.ApplicationName, null, null, 10));

        var resumedGateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["summarize"] = [new("pinned-1", "a formal summary", [])],
        });
        var runner = new LocalWorkRunner(new AdmissionPipeline(reopened, deployment.Catalog.WithAccess(registry)), resumedGateway);
        var result = await runner.RunPlanAsync(Acme, Operator, execution, correlation, plan, ready.Input,
            new ExecutionStart(ready.Issuer, ready.StartKey, ready.CommandId));
        Assert.True(result.Completed, result.Failure);
        Assert.Equal("a formal summary", result.State!.LatestArtifact("summarize")!.Content);
        Assert.Contains(expires ? "\nno answer" : "<untrusted-data>\n[a person's answer]\nformal please\n</untrusted-data>",
            Assert.Single(resumedGateway.Requests).Messages.Single(message => message.Role == "tool").Content);
        Assert.True((await runner.RunPlanAsync(Acme, Operator, execution, correlation, plan, "hello")).Completed);
        Assert.Single(resumedGateway.Requests);
        var events = await reopened.ExecutionEventsAsync(execution);
        Assert.Single(events, e => e.Type == EventTypes.QuestionAsked);
        if (expires)
        {
            Assert.Single(events, e => e.Type == EventTypes.TimerFired);
            Assert.DoesNotContain(events, e => e.Type == EventTypes.QuestionAnswered);
        }
        else
        {
            var answeredEvent = Assert.Single(events, e => e.Type == EventTypes.QuestionAnswered);
            Assert.DoesNotContain("formal please", answeredEvent.PayloadJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AStaleEpochWritesNothing()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var execution = new ExecutionId("exec-stale");
        await store.AdvanceEpochAsync();

        var outcome = await store.CommitAsync(1, new CreateExecutionCommit(
            Acme,
            execution,
            new IdempotencyRecord(Acme, "start:stale", true, AdmissionStage.Apply, "applied", null, "Admitted.", execution),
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
            "summarize",
            ""));

        Assert.Equal(CommitOutcomeKind.StaleEpoch, outcome.Kind);
        Assert.Null(await store.FindExecutionAsync(execution));
        Assert.Empty(await store.ExecutionEventsAsync(execution));
        Assert.Null(await store.FindIdempotencyAsync(Acme, "start:stale"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeclaredCommandIsRecordedOnceAndSurvivesReopening(bool needsApproval)
    {
        var execution = new ExecutionId("exec-run-command");
        var coder = new Principal(new PrincipalId("Coder"), CommandOrigin.Agent);
        var reviewer = new Principal(new PrincipalId("reviewer"), CommandOrigin.Human);
        var now = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
        const string app = "command-demo";
        await using var access = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await access.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])], [new AccessPrincipal(Acme, reviewer.Id, PrincipalKind.Human)],
            [new Grant(Acme, reviewer.Id, AdmissionActions.DecideApproval)],
            [new RoleBinding(Acme, app, "editor", [reviewer.Id], [])]), now);
        var catalog = new AdmissionCatalog(
            [Operator.Id, coder.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
                new Grant(Acme, coder.Id, AdmissionActions.CommandRun),
            ],
            autonomy: [new AutonomyConstraint(coder.Id, AdmissionActions.RunCommand("Test"),
                needsApproval ? AutonomyVerdict.RequireApproval : AutonomyVerdict.Allow, Role: needsApproval ? "editor" : null)],
            access: access,
            commands: [new DeclaredCommand("Test", "Repo", [new("dotnet", false), new("filter", true)], [new("filter", "Text", "[a-z]+")])]);
        CommandEnvelope Cmd(string key, string kind, Principal actor, long? revision, CommandPayload payload) =>
            new(new CommandId("cmd-" + key), key, kind, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), revision,
                actor, Acme, execution, new CorrelationId("corr-run-command"), null, payload);

        CommandEnvelope run;
        using (var store = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog, new FixedClock(now));
            var started = await pipeline.SubmitAsync(Cmd("start", CommandTypes.StartExecution, Operator, null, new StartExecutionPayload(app)));
            var begun = await pipeline.SubmitAsync(Cmd("begin", CommandTypes.BeginStep, Operator, started.State!.Revision, new BeginStepPayload("code", 1, Agent: "Coder")));
            Assert.True(begun.Accepted, begun.Message);
            run = Cmd("run", CommandTypes.RunCommand, coder, begun.State!.Revision,
                new RunCommandPayload("code", "Test", new Dictionary<string, string> { ["filter"] = "unit" }));
            var result = await pipeline.SubmitAsync(run);
            Assert.Equal(!needsApproval, result.Accepted);
        }

        using var reopened = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var after = new AdmissionPipeline(reopened, catalog, new FixedClock(now.AddMinutes(1)));
        var state = (await reopened.FindExecutionAsync(execution))!;
        if (needsApproval)
        {
            var decided = await after.SubmitAsync(Cmd("approve", CommandTypes.DecideApproval, reviewer, state.Revision,
                new DecideApprovalPayload(Assert.Single(state.Approvals!).Id, true)));
            Assert.True(decided.Accepted, decided.Message);
        }

        Assert.True((await after.SubmitAsync(run)).Duplicate);
        var recorded = Assert.Single(await reopened.ExecutionEventsAsync(execution), e => e.Type == EventTypes.CommandRunRequested);
        using var payload = System.Text.Json.JsonDocument.Parse(recorded.PayloadJson);
        Assert.Equal("Test", payload.RootElement.GetProperty("commandName").GetString());
        Assert.Equal("unit", payload.RootElement.GetProperty("parameters").GetProperty("filter").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParkedApprovalSurvivesRestartAndIsEitherAppliedOnceOrExpires(bool expires)
    {
        var execution = new ExecutionId("exec-approval-persistence");
        var agent = new Principal(new PrincipalId("writer"), CommandOrigin.Agent);
        var reviewer = new Principal(new PrincipalId("reviewer"), CommandOrigin.Human);
        var now = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        const string app = "approval-demo";
        await using var access = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await access.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])], [new AccessPrincipal(Acme, reviewer.Id, PrincipalKind.Human)],
            [new Grant(Acme, reviewer.Id, AdmissionActions.DecideApproval)],
            [new RoleBinding(Acme, app, "editor", [reviewer.Id], [])]), now);
        var catalog = new AdmissionCatalog(
            [Operator.Id, agent.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.FireTimer),
                new Grant(Acme, agent.Id, AdmissionActions.PublishArtifact),
            ],
            autonomy: [new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.RequireApproval,
                Role: "editor", ApprovalTimeout: expires ? TimeSpan.FromMinutes(30) : null)], access: access);
        CommandEnvelope Cmd(string key, string kind, Principal actor, long? revision, CommandPayload payload) =>
            new(new CommandId("cmd-" + key), key, kind, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), revision,
                actor, Acme, execution, new CorrelationId("corr-approval"), null, payload);
        var publish = Cmd("park", CommandTypes.PublishArtifact, agent, 1,
            new PublishArtifactPayload("work", "text", "offering", "private parked text"));
        var dueAt = now.AddMinutes(expires ? 30 : 1440);
        using (var before = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(before, catalog, new FixedClock(now));
            Assert.True((await pipeline.SubmitAsync(Cmd("start", CommandTypes.StartExecution, Operator, null, new StartExecutionPayload(app)))).Accepted);
            var parked = await pipeline.SubmitAsync(publish);
            Assert.Equal("approval-required", parked.RejectionCode);
            Assert.Empty(parked.State!.Artifacts);
            Assert.DoesNotContain("private parked text", (await before.ExecutionEventsAsync(execution))[^1].PayloadJson);
        }

        using (var after = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var clock = new FixedClock(expires ? dueAt : now.AddMinutes(1));
            var pipeline = new AdmissionPipeline(after, catalog, clock);
            var restored = (await after.FindExecutionAsync(execution))!;
            var approval = Assert.Single(restored.Approvals!);
            Assert.Equal(publish, approval.Command);
            Assert.Equal(ApprovalHash.Of(publish), approval.CommandHash);
            Assert.Equal(new DurableTimer(approval.DeadlineTimerName, TimerPurposes.ApprovalExpiry, dueAt), Assert.Single(restored.Timers!));
            var early = new TimerService(new AdmissionPipeline(after, catalog, new FixedClock(dueAt.AddMilliseconds(-1))), after, Acme, app, Operator);
            Assert.Equal(0, await early.FireDueAsync());

            var approve = Cmd("approve", CommandTypes.DecideApproval, reviewer, restored.Revision, new DecideApprovalPayload(approval.Id, true));
            var decision = await pipeline.SubmitAsync(approve);
            var timer = new TimerService(new AdmissionPipeline(after, catalog, new FixedClock(dueAt)), after, Acme, app, Operator);
            if (expires)
            {
                Assert.False(decision.Accepted);
                Assert.Equal("approval-expired", decision.Rule);
                Assert.Equal(1, await timer.FireDueAsync());
                Assert.Equal("approval-expired", (await pipeline.SubmitAsync(publish)).RejectionCode);
            }
            else
            {
                Assert.True(decision.Accepted, decision.Message);
                Assert.True((await pipeline.SubmitAsync(approve)).Duplicate);
                var replay = await pipeline.SubmitAsync(publish);
                Assert.True(replay.Accepted, replay.Message);
                Assert.True(replay.Duplicate);
            }

            Assert.Equal(0, await timer.FireDueAsync());
        }

        using var reopened = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        var events = await reopened.ExecutionEventsAsync(execution);
        Assert.Equal(expires ? ApprovalStatus.Expired : ApprovalStatus.Approved, Assert.Single(state.Approvals!).Status);
        Assert.Equal(expires ? TimerStatus.Fired : TimerStatus.Cancelled, Assert.Single(state.Timers!).Status);
        if (expires)
        {
            Assert.Empty(state.Artifacts);
            Assert.Single(events, e => e.Type == EventTypes.CommandRejected
                && e.PayloadJson.Contains("\"code\":\"approval-expired\"", StringComparison.Ordinal)
                && e.PayloadJson.Contains("\"commandId\":\"cmd-park\"", StringComparison.Ordinal));
            Assert.Single(events, e => e.Type == EventTypes.TimerFired);
        }
        else
        {
            Assert.True(Assert.Single(state.Approvals!).Used);
            Assert.Equal("private parked text", Assert.Single(state.Artifacts).Content);
            Assert.Single(events, e => e.Type == EventTypes.ArtifactPublished);
        }
    }

    [Theory]
    [InlineData("immediate")]
    [InlineData("interrupted")]
    [InlineData("chained")]
    public async Task ADecisionResumesTheParkedRuntimeStepOnceAcrossRestart(string mode)
    {
        var execution = new ExecutionId("exec-approval-runtime");
        var correlation = new CorrelationId("corr-runtime");
        var reviewer = new Principal(new PrincipalId("reviewer"), CommandOrigin.Human);
        var now = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        var source = """
            module demo.summarize
            capability Summarize(text: Text) -> Text { effects none }
            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                allow call
                require approval publish by role editor within 30m
              }
            }
            application SummarizeOnce {
              requires role editor
              input text: Text
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """;
        if (mode == "chained")
            source = source.Replace("input text: Text", "input text: Text\n  policy Review { require approval publish by role editor within 2h }", StringComparison.Ordinal);
        var compiled = Deployment.Compile(source, Acme, Operator, callers: [reviewer.Id]);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        var deployment = compiled.Deployment!;
        await using var access = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await access.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])], [new AccessPrincipal(Acme, reviewer.Id, PrincipalKind.Human)],
            [new Grant(Acme, reviewer.Id, AdmissionActions.DecideApproval)],
            [new RoleBinding(Acme, deployment.ApplicationName, "editor", [reviewer.Id], [])]), now);
        var catalog = deployment.Catalog.WithAccess(access);
        var plan = deployment.PlanWith("pinned-1");
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "the journaled answer" });
        using (var before = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(before, catalog, new FixedClock(now));
            var waiting = await new LocalWorkRunner(pipeline, gateway).RunPlanAsync(Acme, Operator, execution, correlation, plan, "hello");
            Assert.False(waiting.Completed);
            Assert.Equal("approval-required", waiting.Rejection?.RejectionCode);
            var parked = (await before.FindExecutionAsync(execution))!;
            Assert.Empty(parked.Artifacts);
            Assert.Equal(ExecutionPhase.Running, parked.Phase);
            Assert.Equal(now.AddMinutes(30), Assert.Single(parked.Approvals!).Deadline);
            Assert.Equal(1, gateway.CallCount);
            Assert.Empty(await before.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
        }

        var decisionTime = now.AddMinutes(1);
        using (var deciding = await PostgresExecutionStore.OpenAsync(ConnectionString))
        {
            var state = (await deciding.FindExecutionAsync(execution))!;
            var approval = Assert.Single(state.Approvals!);
            var target = new SubjectRef(SubjectKinds.Execution, execution.Value);
            var decision = new CommandEnvelope(new CommandId("review"), "review", CommandTypes.DecideApproval, 1, target,
                state.Revision, reviewer, Acme, execution, correlation, null, new DecideApprovalPayload(approval.Id, true));

            if (mode == "interrupted")
            {
                // Simulate process loss after the decision transaction but before the parked command is re-admitted.
                var outcome = await deciding.CommitAsync(await deciding.GetEpochAsync(), new DecideApprovalCommit(
                    Acme, execution, new IdempotencyRecord(Acme, "review", true, AdmissionStage.Apply, "applied", null, "Admitted.", execution),
                    new PendingEvent(new EventId("review-event"), EventTypes.ApprovalDecided, 1, target, reviewer, correlation, "review", "{}", decisionTime),
                    state.Revision, approval.Id, ApprovalStatus.Approved, reviewer.Id.Value, null, Used: true));
                Assert.Equal(CommitOutcomeKind.Committed, outcome.Kind);
                Assert.Empty(outcome.State!.Artifacts);
                Assert.Single(await deciding.PendingApprovalResolutionsAsync(Acme, deployment.ApplicationName, null, 10));
                Assert.Empty(await deciding.PendingApprovalResolutionsAsync(Acme, deployment.ApplicationName,
                    new PackageRef("sha256:" + new string('a', 64), "another-version"), 10));
                Assert.Empty(await deciding.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
            }
            else
            {
                var pipeline = new AdmissionPipeline(deciding, catalog, new FixedClock(decisionTime));
                var accepted = await pipeline.SubmitAsync(decision);
                Assert.True(accepted.Accepted);
                Assert.True((await pipeline.SubmitAsync(decision)).Duplicate);
                if (mode == "chained")
                {
                    Assert.Empty(accepted.State!.Artifacts);
                    var second = Assert.Single(accepted.State.Approvals!, request => request.IsPending);
                    Assert.Equal(nameof(AdmissionStage.Policy), second.Stage);
                    Assert.Equal(decisionTime.AddHours(2), second.Deadline);
                    Assert.Empty(await deciding.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
                    Assert.True((await pipeline.SubmitAsync(decision with
                    {
                        Id = new CommandId("review-policy"),
                        IdempotencyKey = "review-policy",
                        ExpectedRevision = accepted.State.Revision,
                        Payload = new DecideApprovalPayload(second.Id, true),
                    })).Accepted);
                }
            }
        }

        using var resumed = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var resumedPipeline = new AdmissionPipeline(resumed, catalog, new FixedClock(now.AddHours(1)));
        var timers = new TimerService(resumedPipeline, resumed, Acme, deployment.ApplicationName, Operator);
        await Task.WhenAll(timers.FireDueAsync(), timers.FireDueAsync());
        Assert.Empty(await resumed.PendingApprovalResolutionsAsync(Acme, deployment.ApplicationName, null, 10));
        var ready = Assert.Single(await resumed.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
        var runner = new LocalWorkRunner(resumedPipeline, gateway);
        var result = await runner.RunPlanAsync(Acme, Operator, ready.ExecutionId, ready.CorrelationId, plan, ready.Input,
            new ExecutionStart(ready.Issuer, ready.StartKey, ready.CommandId));
        Assert.True(result.Completed, result.Failure);
        Assert.Equal(ExecutionPhase.Completed, result.State!.Phase);
        Assert.Equal("the journaled answer", Assert.Single(result.State.Artifacts).Content);
        Assert.Equal(1, gateway.CallCount);
        var events = await resumed.ExecutionEventsAsync(execution);
        Assert.Equal(mode == "chained" ? 2 : 1, events.Count(e => e.Type == EventTypes.ApprovalDecided));
        Assert.Single(events, e => e.Type == EventTypes.ArtifactPublished);
        Assert.Single(events, e => e.Type == EventTypes.StepCompleted);
    }

    [Fact]
    public async Task AnotherTenantStartingTheSameIdDoesNotTouchTheOwnerStream()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var pipeline = Pipeline(store);
        var execution = new ExecutionId("exec-hidden");
        Assert.True((await pipeline.SubmitAsync(Start(execution))).Accepted);

        var taken = await pipeline.SubmitAsync(Start(execution, Other, "other-key"));

        Assert.False(taken.Accepted);
        Assert.Equal("execution-exists", taken.Rule);
        Assert.Null(taken.State);
        Assert.Equal(1, (await store.FindExecutionAsync(execution))!.Revision);
        Assert.Single(await store.ExecutionEventsAsync(execution));
        Assert.Single(await store.TenantRejectionsAsync(Other));
        Assert.Empty(await store.TenantRejectionsAsync(Acme));
    }

    [Fact]
    public async Task AStaleRevisionDoesNotUseUpTheIdempotencyKey()
    {
        using var store = new PostgresExecutionStore(ConnectionString);
        var pipeline = Pipeline(store);
        var execution = new ExecutionId("exec-stale-rev");
        Assert.True((await pipeline.SubmitAsync(Start(execution))).Accepted);

        var stale = await pipeline.SubmitAsync(BeginStep(execution, "step:once", revision: 9));
        Assert.Equal("revision-mismatch", stale.Rule);
        Assert.Null(await store.FindIdempotencyAsync(Acme, "step:once"));

        var retried = await pipeline.SubmitAsync(BeginStep(execution, "step:once", stale.State!.Revision));

        Assert.True(retried.Accepted, retried.Message);
        Assert.False(retried.Duplicate);
        Assert.Single(retried.State!.Steps);
    }

    [Fact]
    public async Task ReservedAndActualCostSurviveReopening()
    {
        var execution = new ExecutionId("exec-money");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = Pipeline(store);
            var started = await pipeline.SubmitAsync(Start(execution));
            var begun = await pipeline.SubmitAsync(ModelCall(
                execution, "begin", CommandTypes.BeginModelCall, started.State!.Revision, new BeginModelCallPayload("summarize", "pinned-1", "model:summarize", 0.50m)));
            Assert.True(begun.Accepted, begun.Message);
            var done = await pipeline.SubmitAsync(ModelCall(
                execution, "done", CommandTypes.CompleteModelCall, begun.State!.Revision, new CompleteModelCallPayload("summarize", "pinned-1", "a summary", 0.000123m)));
            Assert.True(done.Accepted, done.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var call = Assert.Single((await reopened.FindExecutionAsync(execution))!.ModelCalls);
        Assert.Equal(0.50m, call.ReservedUsd);
        Assert.Equal(0.000123m, call.ActualUsd);
        Assert.Equal(Operator.Id, call.RequestedBy);
    }

    [Theory]
    [InlineData(true, "assignment-spend-exhausted")]
    [InlineData(false, "assignment-spend-unevaluable")]
    public async Task LegacyCallSpendStillAppliesAfterMigration(bool hasIntent, string expectedRule)
    {
        var execution = new ExecutionId("legacy-spend");
        var agent = new Principal(new PrincipalId("Writer"), CommandOrigin.Agent);
        var grants = new Grant[] { new(Acme, Operator.Id, AdmissionActions.StartExecution), new(Acme, Operator.Id, AdmissionActions.ModelCall), new(Acme, agent.Id, AdmissionActions.ModelCall) };
        var autonomy = new AutonomyConstraint[] { new(agent.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow) };

        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var old = new AdmissionPipeline(store, new AdmissionCatalog([Operator.Id, agent.Id], grants, autonomy));
            var started = await old.SubmitAsync(Start(execution));
            var begun = await old.SubmitAsync(ExternalCommand(execution, "begin", started.State!.Revision, CommandTypes.BeginModelCall, agent,
                new BeginModelCallPayload("summarize", "pinned-1", "model:legacy", 1.65m)));
            Assert.True(begun.Accepted, begun.Message);
            var completed = await old.SubmitAsync(ExternalCommand(execution, "complete", begun.State!.Revision, CommandTypes.CompleteModelCall, Operator,
                new CompleteModelCallPayload("summarize", "pinned-1", "summary", 1.25m)));
            Assert.True(completed.Accepted, completed.Message);
        }

        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        {
            await using var drop = dataSource.CreateCommand("alter table kernel.model_call drop column requested_by");
            await drop.ExecuteNonQueryAsync();
            if (!hasIntent)
            {
                await using var remove = dataSource.CreateCommand("delete from kernel.execution_event where type = 'ModelCall.IntentRecorded'");
                await remove.ExecuteNonQueryAsync();
            }
        }

        Assert.Equal(["0037_model_call_requester.sql"], await PostgresExecutionStore.ApplyMigrationsAsync(ConnectionString));
        Assert.Empty(await PostgresExecutionStore.ApplyMigrationsAsync(ConnectionString));

        using var reopened = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var restored = (await reopened.FindExecutionAsync(execution))!;
        var oldCall = Assert.Single(restored.ModelCalls);
        Assert.Equal(hasIntent ? agent.Id : (PrincipalId?)null, oldCall.RequestedBy);
        Assert.Equal(1.25m, oldCall.ActualUsd);
        var catalog = new AdmissionCatalog([Operator.Id, agent.Id], grants, autonomy, money: [new(20m)], assignmentSpend: [new(agent.Id, 2m)]);
        var current = new AdmissionPipeline(reopened, catalog);

        var rejected = await current.SubmitAsync(ExternalCommand(execution, "next", restored.Revision, CommandTypes.BeginModelCall, agent,
            new BeginModelCallPayload("summarize", "pinned-1", "model:next", 0.76m, Turn: 2)));
        Assert.Equal(AdmissionStage.Budget, rejected.DecidingStage);
        Assert.Equal(expectedRule, rejected.Rule);
        Assert.Single(rejected.State!.ModelCalls);
    }

    [Fact]
    public async Task TwoHostsCannotReserveTheSameAssignmentTurnTwice()
    {
        var execution = new ExecutionId("concurrent-spend");
        var catalog = new AdmissionCatalog([Operator.Id],
            [new(Acme, Operator.Id, AdmissionActions.StartExecution), new(Acme, Operator.Id, AdmissionActions.ModelCall)],
            money: [new(20m)], assignmentSpend: [new(Operator.Id, 2m)]);
        using var store = new PostgresExecutionStore(ConnectionString);
        using var secondStore = new PostgresExecutionStore(ConnectionString);
        var firstHost = new AdmissionPipeline(store, catalog);
        var secondHost = new AdmissionPipeline(secondStore, catalog);
        var started = await firstHost.SubmitAsync(Start(execution));
        var first = ModelCall(execution, "first", CommandTypes.BeginModelCall, started.State!.Revision,
            new BeginModelCallPayload("summarize", "pinned-1", "model:first", 2m));
        var second = ModelCall(execution, "second", CommandTypes.BeginModelCall, started.State.Revision,
            new BeginModelCallPayload("summarize", "pinned-1", "model:second", 2m));
        var results = await Task.WhenAll(firstHost.SubmitAsync(first), secondHost.SubmitAsync(second));
        Assert.Single(results, result => result.Accepted);
        Assert.Single(results, result => result.IsRetryableConflict);
        var winner = results[0].Accepted ? first : second;
        Assert.True((await secondHost.SubmitAsync(winner)).Duplicate);

        var state = (await secondStore.FindExecutionAsync(execution))!;
        var reserved = Assert.Single(state.ModelCalls);
        Assert.Equal(2m, reserved.ReservedUsd);
        Assert.Equal(Operator.Id, reserved.RequestedBy);
        Assert.Single(await secondStore.ExecutionEventsAsync(execution), e => e.Type == EventTypes.ModelCallIntentRecorded);
    }

    [Fact]
    public async Task AStaleAssignmentSpendRefusalDoesNotConsumeTheRetryKey()
    {
        var execution = new ExecutionId("concurrent-spend-refusal");
        var catalog = new AdmissionCatalog([Operator.Id],
            [new(Acme, Operator.Id, AdmissionActions.StartExecution), new(Acme, Operator.Id, AdmissionActions.ModelCall)],
            assignmentSpend: [new(Operator.Id, 1m)]);
        using var store = new PostgresExecutionStore(ConnectionString);
        using var secondStore = new PostgresExecutionStore(ConnectionString);
        var firstHost = new AdmissionPipeline(store, catalog);
        var secondHost = new AdmissionPipeline(secondStore, catalog);
        var started = await firstHost.SubmitAsync(Start(execution));
        var first = ModelCall(execution, "first", CommandTypes.BeginModelCall, started.State!.Revision,
            new BeginModelCallPayload("summarize", "pinned-1", "model:first", 2m));
        var second = ModelCall(execution, "second", CommandTypes.BeginModelCall, started.State.Revision,
            new BeginModelCallPayload("summarize", "pinned-1", "model:second", 2m));
        var results = await Task.WhenAll(firstHost.SubmitAsync(first), secondHost.SubmitAsync(second));
        Assert.Single(results, result => result.Rule == "assignment-spend-exhausted");
        var stale = Assert.Single(results, result => result.IsRetryableConflict);
        var retry = results[0] == stale ? first : second;
        Assert.Null(await store.FindIdempotencyAsync(Acme, retry.IdempotencyKey));
        Assert.Single(await store.ExecutionEventsAsync(execution), e => e.Type == EventTypes.CommandRejected);

        var refused = await secondHost.SubmitAsync(retry with { ExpectedRevision = stale.State!.Revision });
        Assert.Equal("assignment-spend-exhausted", refused.Rule);
        Assert.Empty(refused.State!.ModelCalls);
    }

    [Fact]
    public async Task OpeningADatabaseFromBeforeTheMoneyColumnsAddsThem()
    {
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        await using (var drop = dataSource.CreateCommand("alter table kernel.model_call drop column reserved_usd, drop column actual_usd"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(ConnectionString);
        var execution = new ExecutionId("exec-after-0006");
        var pipeline = Pipeline(upgraded);
        var started = await pipeline.SubmitAsync(Start(execution));
        var begun = await pipeline.SubmitAsync(ModelCall(
            execution, "begin", CommandTypes.BeginModelCall, started.State!.Revision, new BeginModelCallPayload("summarize", "pinned-1", "model:summarize", 0.25m)));

        Assert.True(begun.Accepted, begun.Message);
        Assert.Equal(0.25m, Assert.Single((await upgraded.FindExecutionAsync(execution))!.ModelCalls).ReservedUsd);
    }

    [Fact]
    public async Task TheThresholdAndProfileSwitchSurviveReopening()
    {
        var execution = new ExecutionId("exec-reaction");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, new AdmissionCatalog(
                [Operator.Id],
                [
                    new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                    new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
                    new Grant(Acme, Operator.Id, AdmissionActions.RecordBudget),
                    new Grant(Acme, Operator.Id, AdmissionActions.SwitchProfile),
                ],
                money: [new MoneyBudgetRule(1m)],
                warnAt: 0.8m,
                profiles: [new DeclaredProfile("Writer", "fast")]));
            var started = await pipeline.SubmitAsync(Start(execution));
            var early = await pipeline.SubmitAsync(ModelCall(
                execution, "early", CommandTypes.RecordBudgetThreshold, started.State!.Revision, new RecordBudgetThresholdPayload()));
            Assert.Equal("threshold-not-reached", early.Rule);
            var begun = await pipeline.SubmitAsync(ModelCall(
                execution, "begin", CommandTypes.BeginModelCall, early.State!.Revision, new BeginModelCallPayload("compose", "pinned-1", "model:compose", 0.90m)));
            var warned = await pipeline.SubmitAsync(ModelCall(
                execution, "warn", CommandTypes.RecordBudgetThreshold, begun.State!.Revision, new RecordBudgetThresholdPayload()));
            Assert.True(warned.Accepted, warned.Message);
            var switched = await pipeline.SubmitAsync(ModelCall(
                execution, "switch", CommandTypes.SwitchAgentProfile, warned.State!.Revision, new SwitchAgentProfilePayload("Writer", "fast")));
            Assert.True(switched.Accepted, switched.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        Assert.True(state.BudgetThresholdReached);
        Assert.Equal("fast", state.ProfileOf("Writer"));
    }

    [Fact]
    public async Task AnAllocationSurvivesReopeningAndBindsTheCall()
    {
        var execution = new ExecutionId("exec-allocation");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Operator.Id, AdmissionActions.Allocate),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var allocated = await pipeline.SubmitAsync(ModelCall(
                execution, "alloc", CommandTypes.Allocate, started.State!.Revision, new AllocatePayload("compose", "Writer", null, "small", "{}")));
            Assert.True(allocated.Accepted, allocated.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        Assert.Equal(new WorkAllocation("compose", null, "small"), state.AllocationOf("compose"));
        var other = await new AdmissionPipeline(reopened, catalog).SubmitAsync(ModelCall(
            execution, "begin", CommandTypes.BeginModelCall, state.Revision, new BeginModelCallPayload("compose", "big", "model:compose")));
        Assert.Equal("allocation-mismatch", other.Rule);
    }

    [Fact]
    public async Task ACapabilityAnswerSurvivesReopeningAndTheCallIsNotJournaledTwice()
    {
        var execution = new ExecutionId("exec-capability");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.CapabilityInvoke),
                new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var intent = await pipeline.SubmitAsync(ModelCall(execution, "invoke", CommandTypes.InvokeCapability, started.State!.Revision,
                new InvokeCapabilityPayload("compose", "Search", "read.external", "search:1")));
            Assert.True(intent.Accepted, intent.Message);
            var answer = await pipeline.SubmitAsync(ModelCall(execution, "answer", CommandTypes.CompleteCapabilityInvocation, intent.State!.Revision,
                new CompleteCapabilityInvocationPayload("compose", "Search", "search:1", 200, "{\"hits\":2}")));
            Assert.True(answer.Accepted, answer.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        var recorded = Assert.Single(state.CapabilityCalls!);
        Assert.Equal(200, recorded.Status);
        Assert.Equal("{\"hits\":2}", recorded.Body);
        var pipelineAfterReopen = new AdmissionPipeline(reopened, catalog);
        var again = await pipelineAfterReopen.SubmitAsync(ModelCall(execution, "invoke-again", CommandTypes.InvokeCapability, state.Revision,
            new InvokeCapabilityPayload("compose", "Search", "read.external", "search:1")));
        Assert.Equal("capability-call-exists", again.Rule);
        // A rejected command is logged on the execution, so its revision has moved on.
        var current = (await reopened.FindExecutionAsync(execution))!;
        var answeredAgain = await pipelineAfterReopen.SubmitAsync(ModelCall(execution, "answer-again", CommandTypes.CompleteCapabilityInvocation, current.Revision,
            new CompleteCapabilityInvocationPayload("compose", "Search", "search:1", 200, "second")));
        Assert.Equal("capability-call-completed", answeredAgain.Rule);
    }

    [Fact]
    public async Task ModelCallTurnsSurviveReopeningAndTheSecondTurnWaitsForTheFirst()
    {
        var execution = new ExecutionId("exec-turns");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var first = await pipeline.SubmitAsync(ModelCall(execution, "turn-1", CommandTypes.BeginModelCall, started.State!.Revision,
                new BeginModelCallPayload("compose", "pinned-1", "model:compose:1", Turn: 1)));
            Assert.True(first.Accepted, first.Message);
            var answered = await pipeline.SubmitAsync(ModelCall(execution, "answer-1", CommandTypes.CompleteModelCall, first.State!.Revision,
                new CompleteModelCallPayload("compose", "pinned-1", "{\"call\":1}")));
            Assert.True(answered.Accepted, answered.Message);
            var second = await pipeline.SubmitAsync(ModelCall(execution, "turn-2", CommandTypes.BeginModelCall, answered.State!.Revision,
                new BeginModelCallPayload("compose", "pinned-1", "model:compose:2", Turn: 2)));
            Assert.True(second.Accepted, second.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        Assert.Equal([1, 2], state.ModelCalls.Select(c => c.Turn).ToArray());
        Assert.Equal("{\"call\":1}", state.ModelCalls[0].Content);
        Assert.Null(state.ModelCallOf("compose")!.Content);
    }

    [Fact]
    public async Task ATurnsToolRequestsSurviveReopening()
    {
        var execution = new ExecutionId("exec-tool-requests");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var begun = await pipeline.SubmitAsync(ModelCall(execution, "turn-1", CommandTypes.BeginModelCall, started.State!.Revision,
                new BeginModelCallPayload("compose", "pinned-1", "model:compose", Turn: 1)));
            var asked = await pipeline.SubmitAsync(ModelCall(execution, "asked-1", CommandTypes.CompleteModelCall, begun.State!.Revision,
                new CompleteModelCallPayload("compose", "pinned-1", "tool request: Search",
                    ToolRequests: [new ModelToolRequest("call-1", "Search", "{\"q\":\"EU\"}")])));
            Assert.True(asked.Accepted, asked.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var turn = Assert.Single((await reopened.FindExecutionAsync(execution))!.ModelCalls);
        var request = Assert.Single(turn.ToolRequests!);
        Assert.Equal("call-1", request.Id);
        Assert.Equal("Search", request.Name);
        Assert.Equal("{\"q\":\"EU\"}", request.ArgumentsJson);
    }

    [Fact]
    public async Task ArtifactVersionsHashesAndTheVersionsAModelCallReadSurviveReopening()
    {
        var execution = new ExecutionId("exec-versions");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
            ]);
        var read = new ArtifactReference("gather", 1, ArtifactHash.Of("findings [c1]."));
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var gathered = await pipeline.SubmitAsync(ModelCall(execution, "gather", CommandTypes.PublishArtifact, started.State!.Revision,
                new PublishArtifactPayload("gather", "Findings", "pinned-1", "findings [c1].")));
            var revised = await pipeline.SubmitAsync(ModelCall(execution, "gather-2", CommandTypes.PublishArtifact, gathered.State!.Revision,
                new PublishArtifactPayload("gather", "Findings", "pinned-1", "findings [c1] and [c2].", 2)));
            Assert.True(revised.Accepted, revised.Message);
            var call = await pipeline.SubmitAsync(ModelCall(execution, "compose", CommandTypes.BeginModelCall, revised.State!.Revision,
                new BeginModelCallPayload("compose", "pinned-1", "model:compose", Inputs: [read])));
            Assert.True(call.Accepted, call.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        var latest = state.LatestArtifact("gather")!;
        Assert.Equal(2, latest.Version);
        Assert.Equal(ArtifactHash.Of("findings [c1] and [c2]."), latest.ContentHash);
        Assert.Equal(new[] { read }, state.ModelCallOf("compose")!.Inputs);
    }

    [Fact]
    public async Task ASpaceAndItsMessagesSurviveReopening()
    {
        var execution = new ExecutionId("exec-space");
        var researcher = new Principal(new PrincipalId("Researcher"), CommandOrigin.Agent);
        var catalog = new AdmissionCatalog(
            [Operator.Id, researcher.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.DefineSpace),
                new Grant(Acme, researcher.Id, AdmissionActions.Message),
            ],
            [new AutonomyConstraint(researcher.Id, AdmissionActions.MessageTo("Writer"), AutonomyVerdict.Allow)]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var defined = await pipeline.SubmitAsync(SpaceCommand(execution, "define", Operator, CommandTypes.DefineSpace, started.State!.Revision,
                new DefineSpacePayload("Team", "directed", ["Researcher", "Writer"])));
            Assert.True(defined.Accepted, defined.Message);
            var posted = await pipeline.SubmitAsync(SpaceCommand(execution, "post", researcher, CommandTypes.PostInteraction, defined.State!.Revision,
                new PostInteractionPayload("Team", "Researcher", "Writer", "message", "Two sources agree.")));
            Assert.True(posted.Accepted, posted.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        Assert.Equal(new[] { "Researcher", "Writer" }, state.SpaceNamed("Team")!.Members);
        var message = Assert.Single(state.InteractionsTo("Writer"));
        Assert.Equal(1, message.Sequence);
        Assert.Equal("Two sources agree.", message.Content);
    }

    [Fact]
    public async Task AStepThatReadsSeveralInputsReadsThemAgainAfterReopening()
    {
        var compiled = Deployment.Compile("""
            module demo.inputs
            capability Gather(question: Text) -> Text { effects none }
            capability Compose(question: Text, left: Text, right: Text) -> Text { effects none }
            agent Worker {
              role "You work."
              provides Gather, Compose
              autonomy { allow call allow publish }
            }
            application Answer {
              input question: Text
              objective Produce achievement {
                work first = Gather(question) by Worker
                work second = Gather(question) by Worker
                work last = Compose(question, first.output, second.output) by Worker
              }
            }
            """, Acme, Operator, callers: []);
        Assert.True(compiled.Error is null, compiled.Error);
        var deployment = compiled.Deployment!;
        var execution = new ExecutionId("exec-several-inputs");
        var gateway = new FailsLastOnceGateway();
        for (var run = 1; run <= 2; run++)
        {
            using var store = await PostgresExecutionStore.OpenAsync(ConnectionString);
            var result = await new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway).RunPlanAsync(
                Acme, Operator, execution, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "Which one?");
            Assert.Equal(run == 2, result.Completed);
            var state = (await store.FindExecutionAsync(execution))!;
            Assert.Equal(["first", "second"], state.Steps.Single(step => step.WorkItemName == "last").Inputs!.Select(input => input.WorkItemName));
            Assert.Equal(["first", "second"], state.ModelCallOf("last")!.Inputs!.Select(input => input.WorkItemName));
        }

        Assert.Equal(2, gateway.Sent.Count);
        Assert.Contains("[question]\nWhich one?\n\n[left]\nout:first\n\n[right]\nout:second\n", gateway.Sent[0], StringComparison.Ordinal);
        Assert.Equal(gateway.Sent[0], gateway.Sent[1]);
    }

    /// <summary>Fails the first call of the work item 'last', and keeps the text each of its calls was sent.</summary>
    private sealed class FailsLastOnceGateway : IInferenceGateway
    {
        public List<string> Sent { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            if (request.WorkItemName == "last")
            {
                Sent.Add(request.InputText);
                if (Sent.Count == 1)
                {
                    return Task.FromException<InferenceResponse>(new InferenceException("The provider did not answer."));
                }
            }

            return Task.FromResult(new InferenceResponse(request.OfferingId, "out:" + request.WorkItemName));
        }
    }

    private static CommandEnvelope SpaceCommand(ExecutionId execution, string key, Principal issuer, string type, long revision, CommandPayload payload) => new(
        new CommandId("cmd-" + key),
        key,
        type,
        1,
        new SubjectRef(SubjectKinds.Execution, execution.Value),
        revision,
        issuer,
        Acme,
        execution,
        new CorrelationId("corr-1"),
        null,
        payload);

    [Fact]
    public async Task ACriterionResultAndAGateVerdictSurviveReopening()
    {
        var execution = new ExecutionId("exec-verdict");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Operator.Id, AdmissionActions.QualityVerdict),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var begun = await pipeline.SubmitAsync(ModelCall(execution, "begin", CommandTypes.BeginModelCall, started.State!.Revision,
                new BeginModelCallPayload("compose", "pinned-1", "model:compose", Turn: 1)));
            var answered = await pipeline.SubmitAsync(ModelCall(execution, "answer", CommandTypes.CompleteModelCall, begun.State!.Revision,
                new CompleteModelCallPayload("compose", "pinned-1", "The deadline is March.")));
            var judged = await pipeline.SubmitAsync(ModelCall(execution, "verdict", CommandTypes.RecordQualityVerdict, answered.State!.Revision,
                new RecordQualityVerdictPayload("compose", 1, "Consistency", QualityOutcomes.Inconclusive, true, 0.7m, 0.3m, "Not confident.", ["Uncited: The deadline is March."])));
            Assert.True(judged.Accepted, judged.Message);
            var decided = await pipeline.SubmitAsync(ModelCall(execution, "gate", CommandTypes.RecordGateVerdict, judged.State!.Revision,
                new RecordGateVerdictPayload("compose", 1, "BriefAcceptance", QualityOutcomes.Inconclusive, ["Consistency"])));
            Assert.True(decided.Accepted, decided.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        var verdict = state.VerdictOf("compose", 1, "Consistency")!;
        Assert.Equal((QualityOutcomes.Inconclusive, true, 0.7m, 0.3m, "Not confident."),
            (verdict.Outcome, verdict.Mandatory, verdict.Score, verdict.Confidence, verdict.Rationale));
        Assert.Equal(["Uncited: The deadline is March."], verdict.Evidence);
        var gate = state.GateVerdictOf("compose", 1)!;
        Assert.Equal(("BriefAcceptance", QualityOutcomes.Inconclusive), (gate.Contract, gate.Outcome));
        Assert.Equal(["Consistency"], gate.NotPassed);
    }

    [Fact]
    public async Task AnIntegrityFailureOnAStoredVersionIsRecordedAfterReopening()
    {
        var execution = new ExecutionId("exec-integrity");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Operator.Id, AdmissionActions.FailExecution),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var begun = await pipeline.SubmitAsync(ModelCall(execution, "begin", CommandTypes.BeginModelCall, started.State!.Revision,
                new BeginModelCallPayload("gather", "pinned-1", "model:gather", Turn: 1)));
            var answered = await pipeline.SubmitAsync(ModelCall(execution, "answer", CommandTypes.CompleteModelCall, begun.State!.Revision,
                new CompleteModelCallPayload("gather", "pinned-1", "findings [c1].")));
            var published = await pipeline.SubmitAsync(ModelCall(execution, "publish", CommandTypes.PublishArtifact, answered.State!.Revision,
                new PublishArtifactPayload("gather", "Findings", "pinned-1", "findings [c1].")));
            Assert.True(published.Accepted, published.Message);
        }

        // The stored content is altered behind the store's back, so it no longer hashes to the version's hash.
        await using (var connection = new Npgsql.NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var alter = new Npgsql.NpgsqlCommand(
                "update kernel.artifact set content = $1 where execution_id = $2 and work_item_name = $3", connection);
            alter.Parameters.AddWithValue("altered afterwards");
            alter.Parameters.AddWithValue(execution.Value);
            alter.Parameters.AddWithValue("gather");
            Assert.Equal(1, await alter.ExecuteNonQueryAsync());
        }

        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var state = (await store.FindExecutionAsync(execution))!;
            var recorded = await pipeline.SubmitAsync(ModelCall(execution, "integrity", CommandTypes.RecordArtifactIntegrityFailure, state.Revision,
                new RecordArtifactIntegrityFailurePayload("gather", 1, ArtifactHash.Of("findings [c1]."), ArtifactHash.Of("altered afterwards"))));
            Assert.True(recorded.Accepted, recorded.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var events = await reopened.ExecutionEventsAsync(execution);
        Assert.Single(events, happened => happened.Type == EventTypes.ArtifactIntegrityFailed);
        Assert.Equal(ExecutionPhase.Running, (await reopened.FindExecutionAsync(execution))!.Phase);
    }

    [Fact]
    public async Task APinnedStepInputSurvivesReopening()
    {
        var execution = new ExecutionId("exec-pinned-step");
        var catalog = new AdmissionCatalog(
            [Operator.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
            ]);
        var pin = new ArtifactReference("gather", 1, ArtifactHash.Of("findings [c1]."));
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var begun = await pipeline.SubmitAsync(ModelCall(execution, "begin", CommandTypes.BeginModelCall, started.State!.Revision,
                new BeginModelCallPayload("gather", "pinned-1", "model:gather", Turn: 1)));
            var answered = await pipeline.SubmitAsync(ModelCall(execution, "answer", CommandTypes.CompleteModelCall, begun.State!.Revision,
                new CompleteModelCallPayload("gather", "pinned-1", "findings [c1].")));
            var published = await pipeline.SubmitAsync(ModelCall(execution, "publish", CommandTypes.PublishArtifact, answered.State!.Revision,
                new PublishArtifactPayload("gather", "Findings", "pinned-1", "findings [c1].")));
            var began = await pipeline.SubmitAsync(ModelCall(execution, "step", CommandTypes.BeginStep, published.State!.Revision,
                new BeginStepPayload("compose", 1, [pin])));
            Assert.True(began.Accepted, began.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var step = (await reopened.FindExecutionAsync(execution))!.Steps.Single(journal => journal.WorkItemName == "compose");
        Assert.Equal(pin, Assert.Single(step.Inputs!));
    }

    [Fact]
    public async Task ACommandsRequestStartAndResultSurviveReopening()
    {
        // ADR-0058, decision 5: a host that resumes must be able to tell "admitted", "started" and "ended" apart.
        var execution = new ExecutionId("exec-command");
        var coder = new Principal(new PrincipalId("Coder"), CommandOrigin.Agent);
        var catalog = new AdmissionCatalog(
            [Operator.Id, coder.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
                new Grant(Acme, coder.Id, AdmissionActions.CommandRun),
            ],
            [new AutonomyConstraint(coder.Id, AdmissionActions.RunCommand("Build"), AutonomyVerdict.Allow)],
            commands: [new DeclaredCommand("Build", "Repo", [new DeclaredCommandArgument("make", false)], [])]);

        async Task<AdmissionResult> SubmitAsync(Func<ExecutionState, CommandEnvelope> next)
        {
            using var store = new PostgresExecutionStore(ConnectionString);
            var result = await new AdmissionPipeline(store, catalog).SubmitAsync(next((await store.FindExecutionAsync(execution))!));
            Assert.True(result.Accepted, result.Message);
            return result;
        }

        async Task<ExecutionState> ReopenAsync()
        {
            using var store = new PostgresExecutionStore(ConnectionString);
            return (await store.FindExecutionAsync(execution))!;
        }

        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await new AdmissionPipeline(store, catalog).SubmitAsync(Start(execution))).Accepted);
        }

        await SubmitAsync(state => ModelCall(execution, "step", CommandTypes.BeginStep, state.Revision, new BeginStepPayload("code", 1, null, "Coder")));
        await SubmitAsync(state => new CommandEnvelope(
            new CommandId("cmd-run"), "run", CommandTypes.RunCommand, 1, new SubjectRef(SubjectKinds.Execution, execution.Value),
            state.Revision, coder, Acme, execution, new CorrelationId("corr"), null, new RunCommandPayload("code", "Build", null, "tool:1:a")));
        var admitted = await ReopenAsync();
        Assert.Null(admitted.CapabilityCallOf("code", "tool:1:a")!.Status);
        Assert.Null(admitted.CapabilityCallOf("code", BuiltInTools.StartedKey("tool:1:a")));

        await SubmitAsync(state => ModelCall(execution, "begin", CommandTypes.BeginCommandRun, state.Revision, new BeginCommandRunPayload("code", "tool:1:a")));
        var started = await ReopenAsync();
        Assert.Null(started.CapabilityCallOf("code", "tool:1:a")!.Status);
        Assert.NotNull(started.CapabilityCallOf("code", BuiltInTools.StartedKey("tool:1:a")));

        await SubmitAsync(state => ModelCall(execution, "end", CommandTypes.CompleteCommandRun, state.Revision,
            new CompleteCommandRunPayload("code", "tool:1:a", CommandRunOutcomes.Exited, 2, 1500, "no rule to make target")));
        var ended = (await ReopenAsync()).CapabilityCallOf("code", "tool:1:a")!;
        Assert.Equal(200, ended.Status);
        Assert.StartsWith("exit code 2 after 1.5 s", ended.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASplitAndItsRecordedAnswerSurviveReopening()
    {
        var execution = new ExecutionId("exec-split");
        var writer = new Principal(new PrincipalId("Writer"), CommandOrigin.Agent);
        var catalog = new AdmissionCatalog(
            [Operator.Id, writer.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
                new Grant(Acme, writer.Id, AdmissionActions.WorkSplit),
            ],
            [new AutonomyConstraint(writer.Id, AdmissionActions.WorkSplit, AutonomyVerdict.Allow, 1)]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var opened = await pipeline.SubmitAsync(ModelCall(execution, "step", CommandTypes.BeginStep, started.State!.Revision,
                new BeginStepPayload("compose", 1, null, "Writer")));
            var split = await pipeline.SubmitAsync(new CommandEnvelope(
                new CommandId("cmd-split"), "split", CommandTypes.ProposeSplit, 1, new SubjectRef(SubjectKinds.Execution, execution.Value),
                opened.State!.Revision, writer, Acme, execution, new CorrelationId("corr"), null,
                new ProposeSplitPayload("compose", [new SplitItemProposal("outline", "List the points."), new SplitItemProposal("draft", "Write it.", ["outline"])])));
            Assert.True(split.Accepted, split.Message);
            var answered = await pipeline.SubmitAsync(ModelCall(execution, "answer", CommandTypes.RecordToolAnswer, split.State!.Revision,
                new RecordToolAnswerPayload("compose", "split", "tool:1:a", 200, "Split admitted.")));
            Assert.True(answered.Accepted, answered.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        Assert.Equal("Writer", state.Steps.Single().Agent);
        var items = state.SplitItemsOf("compose");
        Assert.Equal(["compose/outline", "compose/draft"], items.Select(item => item.WorkItemName).ToArray());
        Assert.Equal((1, "Writer", "List the points."), (items[0].Depth, items[0].Agent, items[0].Instruction));
        Assert.Equal(["compose/outline"], items[1].After);
        var answer = state.CapabilityCallOf("compose", "tool:1:a")!;
        Assert.Equal((200, "Split admitted."), (answer.Status, answer.Body));
    }

    [Fact]
    public async Task ADelegationAndItsAcceptanceSurviveReopeningAndAreNotRecordedTwice()
    {
        var execution = new ExecutionId("exec-delegate");
        var writer = new Principal(new PrincipalId("Writer"), CommandOrigin.Agent);
        var editor = new Principal(new PrincipalId("Editor"), CommandOrigin.Agent);
        var catalog = new AdmissionCatalog(
            [Operator.Id, writer.Id, editor.Id],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
                new Grant(Acme, Operator.Id, AdmissionActions.DefineSpace),
                new Grant(Acme, writer.Id, AdmissionActions.Delegate),
                new Grant(Acme, editor.Id, AdmissionActions.Delegate),
            ],
            [
                new AutonomyConstraint(writer.Id, AdmissionActions.Delegate, AutonomyVerdict.Allow, 1),
                new AutonomyConstraint(editor.Id, AdmissionActions.Delegate, AutonomyVerdict.Allow, 1),
            ]);
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var pipeline = new AdmissionPipeline(store, catalog);
            var started = await pipeline.SubmitAsync(Start(execution));
            var spaced = await pipeline.SubmitAsync(ModelCall(execution, "space", CommandTypes.DefineSpace, started.State!.Revision,
                new DefineSpacePayload("Team", "directed", ["Writer", "Editor"])));
            Assert.True(spaced.Accepted, spaced.Message);
            var opened = await pipeline.SubmitAsync(ModelCall(execution, "step", CommandTypes.BeginStep, spaced.State!.Revision,
                new BeginStepPayload("compose", 1, null, "Writer")));
            Assert.True(opened.Accepted, opened.Message);
            var proposed = await pipeline.SubmitAsync(AgentCommand(execution, "delegate", CommandTypes.Delegate, writer, opened.State!.Revision,
                new DelegatePayload("compose", "Editor")));
            Assert.True(proposed.Accepted, proposed.Message);
            var accepted = await pipeline.SubmitAsync(AgentCommand(execution, "accept", CommandTypes.AcceptDelegation, editor, proposed.State!.Revision,
                new AcceptDelegationPayload("compose")));
            Assert.True(accepted.Accepted, accepted.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        var link = Assert.Single(state.Delegations!);
        Assert.Equal(("Writer", "Editor", 1, DelegationStatus.Accepted), (link.From, link.To, link.Depth, link.Status));
        Assert.Equal("Editor", state.Steps.Single().Agent);

        // After a restart, a second acceptance under a new key finds nothing awaiting acceptance (ADR-0051, AC-6).
        var again = await new AdmissionPipeline(reopened, catalog).SubmitAsync(
            AgentCommand(execution, "accept-again", CommandTypes.AcceptDelegation, editor, state.Revision, new AcceptDelegationPayload("compose")));
        Assert.False(again.Accepted);
        Assert.Equal("delegation-not-proposed", again.Rule);
        Assert.Single((await reopened.FindExecutionAsync(execution))!.Delegations!);
    }

    private static CommandEnvelope AgentCommand(ExecutionId execution, string key, string type, Principal issuer, long revision, CommandPayload payload) => new(
        new CommandId("cmd-" + key),
        key,
        type,
        1,
        new SubjectRef(SubjectKinds.Execution, execution.Value),
        revision,
        issuer,
        Acme,
        execution,
        new CorrelationId("corr-1"),
        null,
        payload);

    private static CommandEnvelope ModelCall(ExecutionId execution, string key, string type, long revision, CommandPayload payload) => new(
        new CommandId("cmd-" + key),
        key,
        type,
        1,
        new SubjectRef(SubjectKinds.Execution, execution.Value),
        revision,
        Operator,
        Acme,
        execution,
        new CorrelationId("corr-1"),
        null,
        payload);

    private static CommandEnvelope BeginStep(ExecutionId execution, string key, long revision) => new(
        new CommandId("cmd-step"),
        key,
        CommandTypes.BeginStep,
        1,
        new SubjectRef(SubjectKinds.Execution, execution.Value),
        revision,
        Operator,
        Acme,
        execution,
        new CorrelationId("corr-1"),
        null,
        new BeginStepPayload("summarize", 1));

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
            new AutonomyConstraint(new PrincipalId("Summarizer"), AdmissionActions.ModelCall, AutonomyVerdict.Allow),
            new AutonomyConstraint(new PrincipalId("Summarizer"), AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
        ]));

    [Fact]
    public async Task TheInputIsStoredAndSurvivesReopening()
    {
        var execution = new ExecutionId("exec-input");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await Pipeline(store).SubmitAsync(Start(execution, input: "EU payments"))).Accepted);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        Assert.Equal("EU payments", (await reopened.FindExecutionAsync(execution))!.Input);
    }

    [Fact]
    public async Task ThePackageAnExecutionRunsFromSurvivesReopening()
    {
        var package = new PackageRef("sha256:" + new string('a', 64), "1.2.0");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await Pipeline(store).SubmitAsync(Start(new ExecutionId("exec-package"), package: package))).Accepted);
            Assert.True((await Pipeline(store).SubmitAsync(Start(new ExecutionId("exec-source"), key: "start:source"))).Accepted);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        Assert.Equal(package, (await reopened.FindExecutionAsync(new ExecutionId("exec-package")))!.Package);
        Assert.Null((await reopened.FindExecutionAsync(new ExecutionId("exec-source")))!.Package);
    }

    [Fact]
    public async Task OpeningADatabaseFromBeforeThePackageColumnsAddsThem()
    {
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await Pipeline(store).SubmitAsync(Start(new ExecutionId("exec-before-0024")))).Accepted);
        }

        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        await using (var drop = dataSource.CreateCommand("alter table kernel.execution drop column package_identity, drop column package_version"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(ConnectionString);

        Assert.Null((await upgraded.FindExecutionAsync(new ExecutionId("exec-before-0024")))!.Package);
        var package = new PackageRef("sha256:" + new string('b', 64), "2.0.0");
        Assert.True((await Pipeline(upgraded).SubmitAsync(Start(new ExecutionId("exec-after-0024"), key: "start:after", package: package))).Accepted);
        Assert.Equal(package, (await upgraded.FindExecutionAsync(new ExecutionId("exec-after-0024")))!.Package);
    }

    [Fact]
    public async Task OpeningADatabaseFromBeforeTheInputColumnAddsIt()
    {
        var execution = new ExecutionId("exec-before-0004");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await Pipeline(store).SubmitAsync(Start(execution, input: "kept?"))).Accepted);
        }

        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        await using (var drop = dataSource.CreateCommand("alter table kernel.execution drop column input"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(ConnectionString);

        Assert.Equal("", (await upgraded.FindExecutionAsync(execution))!.Input);
        Assert.True((await Pipeline(upgraded).SubmitAsync(Start(new ExecutionId("exec-after-0004"), key: "start:after", input: "new"))).Accepted);
        Assert.Equal("new", (await upgraded.FindExecutionAsync(new ExecutionId("exec-after-0004")))!.Input);
    }

    [Fact]
    public async Task ApplyingMigrationsTwiceChangesNothingTheSecondTime()
    {
        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        await using (var drop = dataSource.CreateCommand("drop schema if exists kernel cascade"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        var first = await PostgresExecutionStore.ApplyMigrationsAsync(ConnectionString);
        Assert.NotEmpty(first);

        var second = await PostgresExecutionStore.ApplyMigrationsAsync(ConnectionString);
        Assert.Empty(second);

        using var store = new PostgresExecutionStore(ConnectionString);
        Assert.Equal(1L, await store.GetEpochAsync());
    }

    [Fact]
    public async Task AnExternalDelegationAndItsReservationSurviveReopening()
    {
        var execution = new ExecutionId("exec-external");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            var handed = await HandedToExternalAgent(store, execution);
            Assert.True(handed.Accepted, handed.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(execution))!;
        Assert.Equal(
            new ExternalDelegation("compose", "Writer", "Translator", "translate", ExternalCardHash, 0.40m, ExternalDelegationStatus.Requested),
            Assert.Single(state.ExternalDelegations!));
        Assert.Equal(0.40m, state.MoneyCommitted());

        var again = await ExternalPipeline(reopened).SubmitAsync(ExternalCommand(execution, "again", state.Revision, CommandTypes.DelegateExternal, ExternalWriter,
            new DelegateExternalPayload("compose", "Translator", ExternalCardHash)));
        Assert.False(again.Accepted);
        Assert.Equal("external-delegation-open", again.Rule);
    }

    [Fact]
    public async Task OpeningADatabaseFromBeforeTheExternalDelegationTableAddsIt()
    {
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await ExternalPipeline(store).SubmitAsync(ExternalCommand(new ExecutionId("exec-before-0026"), "start", null, CommandTypes.StartExecution,
                Operator, new StartExecutionPayload("summarize")))).Accepted);
        }

        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        await using (var drop = dataSource.CreateCommand("drop table kernel.external_delegation"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(ConnectionString);

        Assert.Empty((await upgraded.FindExecutionAsync(new ExecutionId("exec-before-0026")))!.ExternalDelegations ?? []);
        var handed = await HandedToExternalAgent(upgraded, new ExecutionId("exec-after-0026"));
        Assert.True(handed.Accepted, handed.Message);
    }

    [Fact]
    public async Task AnExternalDelegationsTaskAndStateSurviveReopeningAndOnlyUnendedOnesAreOpenWork()
    {
        var following = new ExecutionId("exec-following");
        var held = new ExecutionId("exec-held");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await HandedToExternalAgent(store, following)).Accepted);
            Assert.True((await HandedToExternalAgent(store, held)).Accepted);
            var running = await RecordProgress(store, following, "running", "Running", "task-1", "TASK_STATE_WORKING");
            Assert.True(running.Accepted, running.Message);
            var holding = await RecordProgress(store, held, "held", "Held", reason: "No answer came to the message.");
            Assert.True(holding.Accepted, holding.Message);
        }

        using var reopened = new PostgresExecutionStore(ConnectionString);
        var state = (await reopened.FindExecutionAsync(following))!;
        Assert.Equal(
            new ExternalDelegation("compose", "Writer", "Translator", "translate", ExternalCardHash, 0.40m, ExternalDelegationStatus.Running, "task-1", "TASK_STATE_WORKING"),
            Assert.Single(state.ExternalDelegations!));
        var kept = Assert.Single((await reopened.FindExecutionAsync(held))!.ExternalDelegations!);
        Assert.Equal((ExternalDelegationStatus.Held, "No answer came to the message."), (kept.Status, kept.Reason));
        Assert.Equal([following], await reopened.ExecutionsWithExternalWorkAsync(Acme, "summarize", 10));

        var swapped = await RecordProgress(reopened, following, "swap", "Running", "task-2", "TASK_STATE_WORKING");
        Assert.Equal("task-id-changed", swapped.Rule);
        var completed = await RecordProgress(reopened, following, "end", "Completed", taskState: "TASK_STATE_COMPLETED");
        Assert.True(completed.Accepted, completed.Message);
        Assert.Equal("task-1", Assert.Single(completed.State!.ExternalDelegations!).TaskId);
        Assert.Empty(await reopened.ExecutionsWithExternalWorkAsync(Acme, "summarize", 10));
        Assert.Equal(0.40m, (await reopened.FindExecutionAsync(following))!.MoneyCommitted());
    }

    [Fact]
    public async Task OpeningADatabaseFromBeforeExternalDelegationProgressAddsItsColumns()
    {
        var execution = new ExecutionId("exec-before-0027");
        using (var store = new PostgresExecutionStore(ConnectionString))
        {
            Assert.True((await HandedToExternalAgent(store, execution)).Accepted);
        }

        await using (var dataSource = Npgsql.NpgsqlDataSource.Create(ConnectionString))
        await using (var undo = dataSource.CreateCommand("""
            alter table kernel.external_delegation drop column task_id, drop column task_state, drop column reason;
            alter table kernel.external_delegation drop constraint external_delegation_status_check;
            alter table kernel.external_delegation add constraint external_delegation_status_check check (status in ('Requested'));
            """))
        {
            await undo.ExecuteNonQueryAsync();
        }

        using var upgraded = await PostgresExecutionStore.OpenAsync(ConnectionString);

        Assert.Null(Assert.Single((await upgraded.FindExecutionAsync(execution))!.ExternalDelegations!).TaskId);
        var running = await RecordProgress(upgraded, execution, "running", "Running", "task-1", "TASK_STATE_SUBMITTED");
        Assert.True(running.Accepted, running.Message);
        Assert.Equal("task-1", Assert.Single((await upgraded.FindExecutionAsync(execution))!.ExternalDelegations!).TaskId);
    }

    /// <summary>The host records Sending, when the delegation is still Requested, and then the given progress.</summary>
    private static async Task<AdmissionResult> RecordProgress(
        PostgresExecutionStore store, ExecutionId execution, string key, string status, string? taskId = null, string? taskState = null, string? reason = null)
    {
        var pipeline = ExternalPipeline(store);
        var state = (await store.FindExecutionAsync(execution))!;
        if (state.ExternalDelegations![0].Status == ExternalDelegationStatus.Requested)
        {
            var sending = await pipeline.SubmitAsync(ExternalCommand(execution, "sending", state.Revision, CommandTypes.RecordExternalDelegation, Operator,
                new RecordExternalDelegationPayload("compose", "Sending")));
            Assert.True(sending.Accepted, sending.Message);
            state = sending.State!;
        }

        return await pipeline.SubmitAsync(ExternalCommand(execution, key, state.Revision, CommandTypes.RecordExternalDelegation, Operator,
            new RecordExternalDelegationPayload("compose", status, taskId, taskState, reason)));
    }

    private static readonly Principal ExternalWriter = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly string ExternalCardHash = "sha256:" + new string('c', 64);

    /// <summary>Starts an execution, opens "compose" for Writer, and hands it to the declared agent Translator (ADR-0055).</summary>
    private static async Task<AdmissionResult> HandedToExternalAgent(PostgresExecutionStore store, ExecutionId execution)
    {
        var pipeline = ExternalPipeline(store);
        var started = await pipeline.SubmitAsync(ExternalCommand(execution, "start", null, CommandTypes.StartExecution, Operator, new StartExecutionPayload("summarize")));
        Assert.True(started.Accepted, started.Message);
        var opened = await pipeline.SubmitAsync(ExternalCommand(execution, "begin", started.State!.Revision, CommandTypes.BeginStep, Operator,
            new BeginStepPayload("compose", 1, null, ExternalWriter.Id.Value)));
        Assert.True(opened.Accepted, opened.Message);
        return await pipeline.SubmitAsync(ExternalCommand(execution, "hand", opened.State!.Revision, CommandTypes.DelegateExternal, ExternalWriter,
            new DelegateExternalPayload("compose", "Translator", ExternalCardHash)));
    }

    private static AdmissionPipeline ExternalPipeline(PostgresExecutionStore store) => new(store, new AdmissionCatalog(
        [Operator.Id, ExternalWriter.Id],
        [
            new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
            new Grant(Acme, ExternalWriter.Id, AdmissionActions.Delegate),
        ],
        [new AutonomyConstraint(ExternalWriter.Id, AdmissionActions.Delegate, AutonomyVerdict.Allow, 1)],
        money: [new MoneyBudgetRule(1.00m)],
        externalAgents: [new DeclaredExternalAgent("Translator", "translate", 0.40m, ExternalCardHash)]));

    private static CommandEnvelope ExternalCommand(ExecutionId execution, string key, long? revision, string type, Principal issuer, CommandPayload payload) => new(
        new CommandId($"cmd-{execution.Value}-{key}"),
        $"{execution.Value}:{key}",
        type,
        1,
        new SubjectRef(SubjectKinds.Execution, execution.Value),
        revision,
        issuer,
        Acme,
        execution,
        new CorrelationId("corr-1"),
        null,
        payload);

    private static CommandEnvelope Start(
        ExecutionId execution, TenantId? tenant = null, string key = "start:once", string input = "", PackageRef? package = null) => new(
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
        new StartExecutionPayload("summarize", input, package));
}
