using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

public class AdmissionPipelineTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);
    private static readonly Principal Intruder = new(new PrincipalId("intruder"), CommandOrigin.Human);
    private static readonly DateTimeOffset When = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void StartExecutionAdmitsAndRecordsOneEvent()
    {
        var (pipeline, store) = Harness();

        var result = pipeline.Submit(Start());

        Assert.True(result.Accepted);
        Assert.False(result.Duplicate);
        Assert.Equal(AdmissionStage.Apply, result.DecidingStage);
        Assert.Equal("applied", result.Rule);
        Assert.Null(result.RejectionCode);
        Assert.Equal(ExecutionPhase.Running, result.State!.Phase);
        Assert.Equal(1, result.State.Revision);
        Assert.Equal("summarize", result.State.ApplicationName);

        var events = store.ExecutionEvents(new ExecutionId("exec-1"));
        var started = Assert.Single(events);
        Assert.Equal(EventTypes.ExecutionStarted, started.Type);
        Assert.Equal(1, started.Sequence);
        Assert.Equal("cmd-1", started.CausationId);
        Assert.Equal(new CorrelationId("corr-1"), started.CorrelationId);
        Assert.Equal(When, started.OccurredAt);
        Assert.Contains("summarize", started.PayloadJson, StringComparison.Ordinal);

        Assert.Equal(
            new[]
            {
                AdmissionStage.Envelope, AdmissionStage.Deduplication, AdmissionStage.Authentication,
                AdmissionStage.Permission, AdmissionStage.StateValidity, AdmissionStage.Autonomy,
                AdmissionStage.Policy, AdmissionStage.Budget, AdmissionStage.ApprovalRouting, AdmissionStage.Apply,
            },
            result.Trace.Select(t => t.Stage).ToArray());
        Assert.Equal(
            Array.Empty<AdmissionStage>(),
            result.Trace.Where(t => t.Outcome == StageOutcome.Deferred).Select(t => t.Stage).ToArray());
    }

    [Fact]
    public void DuplicateIdempotencyKeyReturnsTheEarlierDecisionAndWritesNothingNew()
    {
        var (pipeline, store) = Harness();
        var first = pipeline.Submit(Start(key: "same"));

        var second = pipeline.Submit(Start(key: "same", commandId: "cmd-2"));

        Assert.True(second.Duplicate);
        Assert.Equal(first.Accepted, second.Accepted);
        Assert.Equal(first.DecidingStage, second.DecidingStage);
        Assert.Equal(first.Rule, second.Rule);
        Assert.Equal(first.Message, second.Message);
        Assert.Equal(AdmissionStage.Deduplication, Assert.Single(second.Trace).Stage);
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
    }

    [Fact]
    public void TheSameKeyInAnotherTenantIsADifferentCommand()
    {
        var (pipeline, store) = Harness();

        Assert.True(pipeline.Submit(Start(key: "same")).Accepted);
        Assert.True(pipeline.Submit(Start(key: "same", tenant: Other, execution: "exec-2")).Accepted);

        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-2")));
    }

    [Fact]
    public void StartingAnExistingExecutionIsAConflictAndStaysIdempotent()
    {
        var (pipeline, store) = Harness();
        pipeline.Submit(Start(key: "first"));

        var conflict = pipeline.Submit(Start(key: "second"));
        var replay = pipeline.Submit(Start(key: "second", commandId: "cmd-9"));

        Assert.False(conflict.Accepted);
        Assert.Equal(AdmissionStage.StateValidity, conflict.DecidingStage);
        Assert.Equal("execution-exists", conflict.Rule);
        Assert.Equal("conflict", conflict.RejectionCode);
        Assert.Equal(ExecutionPhase.Running, conflict.State!.Phase);
        Assert.Equal(2, conflict.State.Revision);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.CommandRejected },
            store.ExecutionEvents(new ExecutionId("exec-1")).Select(e => e.Type).ToArray());

        Assert.True(replay.Duplicate);
        Assert.Equal(conflict.Message, replay.Message);
        Assert.Equal(2, store.ExecutionEvents(new ExecutionId("exec-1")).Count);
    }

    [Fact]
    public void CancelRequiresTheCurrentRevisionThenStopsTheExecution()
    {
        var (pipeline, store) = Harness();
        pipeline.Submit(Start());
        var id = new ExecutionId("exec-1");

        var missingRevision = pipeline.Submit(Cancel(key: "no-rev"));
        Assert.Equal("revision-required", missingRevision.Rule);
        Assert.Equal(2, missingRevision.State!.Revision);

        var wrongRevision = pipeline.Submit(Cancel(key: "wrong-rev", revision: 1));
        Assert.Equal("revision-mismatch", wrongRevision.Rule);
        Assert.Equal(3, wrongRevision.State!.Revision);

        var cancelled = pipeline.Submit(Cancel(key: "stop", revision: 3, reason: "caller asked"));
        Assert.True(cancelled.Accepted);
        Assert.Equal(ExecutionPhase.Cancelled, cancelled.State!.Phase);
        Assert.Equal(4, cancelled.State.Revision);

        var events = store.ExecutionEvents(id);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.CommandRejected, EventTypes.CommandRejected, EventTypes.ExecutionCancelled },
            events.Select(e => e.Type).ToArray());
        Assert.Equal(Enumerable.Range(1, 4).Select(n => (long)n), events.Select(e => e.Sequence));
        Assert.Contains("caller asked", events[^1].PayloadJson, StringComparison.Ordinal);

        var again = pipeline.Submit(Cancel(key: "again", revision: 4));
        Assert.Equal("phase-disallows", again.Rule);
        Assert.Equal(ExecutionPhase.Cancelled, store.FindExecution(id)!.Phase);
    }

    [Fact]
    public void PublishArtifactRecordsThePinnedOfferingAndRejectsASecondWrite()
    {
        var (pipeline, store) = Harness();
        var started = pipeline.Submit(Start());
        var id = new ExecutionId("exec-1");

        var published = pipeline.Submit(Publish(key: "pub", revision: started.State!.Revision, content: "a short summary", offering: "pinned-1"));

        Assert.True(published.Accepted);
        var artifact = Assert.Single(published.State!.Artifacts);
        Assert.Equal("summarize", artifact.WorkItemName);
        Assert.Equal("Text", artifact.ArtifactType);
        Assert.Equal("pinned-1", artifact.OfferingId);
        Assert.Equal("a short summary", artifact.Content);
        Assert.Equal(2, published.State.Revision);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.ArtifactPublished },
            store.ExecutionEvents(id).Select(e => e.Type).ToArray());
        Assert.Contains("pinned-1", store.ExecutionEvents(id)[1].PayloadJson, StringComparison.Ordinal);

        var replay = pipeline.Submit(Publish(key: "pub", revision: 2, commandId: "cmd-replay"));
        Assert.True(replay.Duplicate);
        Assert.Single(store.FindExecution(id)!.Artifacts);

        var second = pipeline.Submit(Publish(key: "pub-2", revision: 2, content: "other"));
        Assert.Equal("artifact-exists", second.Rule);
        Assert.Single(store.FindExecution(id)!.Artifacts);

        var cancelled = pipeline.Submit(Cancel(key: "stop", revision: second.State!.Revision));
        Assert.True(cancelled.Accepted);
        Assert.Single(cancelled.State!.Artifacts);

        var afterStop = pipeline.Submit(Publish(key: "pub-3", revision: cancelled.State.Revision));
        Assert.Equal("phase-disallows", afterStop.Rule);
    }

    [Fact]
    public void AStepCompletesOnlyAfterItsArtifactIsPublished()
    {
        var (pipeline, store) = Harness();
        var started = pipeline.Submit(Start());
        var id = new ExecutionId("exec-1");

        var missing = pipeline.Submit(StepCommand(CommandTypes.CompleteStep, "complete-missing", started.State!.Revision, new CompleteStepPayload("summarize")));
        Assert.Equal("step-missing", missing.Rule);

        var opened = pipeline.Submit(StepCommand(CommandTypes.BeginStep, "begin", missing.State!.Revision, new BeginStepPayload("summarize", 1)));
        Assert.True(opened.Accepted, opened.Message);
        Assert.Null(Assert.Single(opened.State!.Steps).Outcome);

        var early = pipeline.Submit(StepCommand(CommandTypes.CompleteStep, "complete-early", opened.State.Revision, new CompleteStepPayload("summarize")));
        Assert.Equal("artifact-missing", early.Rule);

        var published = pipeline.Submit(Publish(key: "pub", revision: early.State!.Revision));
        Assert.True(published.Accepted, published.Message);

        var closed = pipeline.Submit(StepCommand(CommandTypes.CompleteStep, "complete", published.State!.Revision, new CompleteStepPayload("summarize")));
        Assert.True(closed.Accepted, closed.Message);
        Assert.Equal("completed", Assert.Single(closed.State!.Steps).Outcome);
        Assert.Equal(
            new[]
            {
                EventTypes.ExecutionStarted,
                EventTypes.CommandRejected,
                EventTypes.StepStarted,
                EventTypes.CommandRejected,
                EventTypes.ArtifactPublished,
                EventTypes.StepCompleted,
            },
            store.ExecutionEvents(id).Select(e => e.Type).ToArray());

        var again = pipeline.Submit(StepCommand(CommandTypes.BeginStep, "begin-again", closed.State.Revision, new BeginStepPayload("summarize", 1)));
        Assert.Equal("step-exists", again.Rule);
    }

    [Fact]
    public void AnAgentPublishIsDeniedUnlessAutonomyAllowsIt()
    {
        var agent = new Principal(new PrincipalId("Summarizer"), CommandOrigin.Agent);
        var (denied, deniedStore) = AgentPipeline();
        var started = denied.Submit(Start());
        var blocked = denied.Submit(AgentPublish(agent, "pub-denied", started.State!.Revision));

        Assert.Equal("default-deny", blocked.Rule);
        Assert.Equal("autonomy", blocked.RejectionCode);
        Assert.Empty(blocked.State!.Artifacts);
        Assert.Contains(
            EventTypes.CommandRejected,
            deniedStore.ExecutionEvents(new ExecutionId("exec-1")).Select(e => e.Type));

        var (allowed, _) = AgentPipeline(new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.Allow));
        var open = allowed.Submit(Start());
        var published = allowed.Submit(AgentPublish(agent, "pub-allowed", open.State!.Revision));
        Assert.True(published.Accepted, published.Message);
        Assert.Single(published.State!.Artifacts);

        var (conflicted, _) = AgentPipeline(
            new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.Allow),
            new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.Deny));
        var running = conflicted.Submit(Start());
        var deniedByRule = conflicted.Submit(AgentPublish(agent, "pub-deny", running.State!.Revision));
        Assert.Equal("autonomy-deny", deniedByRule.Rule);
        Assert.Empty(deniedByRule.State!.Artifacts);

        var (approval, _) = AgentPipeline(new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.RequireApproval));
        var waiting = approval.Submit(Start());
        var parked = approval.Submit(AgentPublish(agent, "pub-approval", waiting.State!.Revision));
        Assert.Equal("require-approval", parked.Rule);
        Assert.Empty(parked.State!.Artifacts);
    }

    [Fact]
    public void PolicyDenyRejectsAPublishThatAutonomyAllows()
    {
        var agent = new Principal(new PrincipalId("Summarizer"), CommandOrigin.Agent);
        var (pipeline, store) = PolicyPipeline(
            new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.Allow),
            new PolicyConstraint("publish", AutonomyVerdict.Allow),
            new PolicyConstraint("publish", AutonomyVerdict.Deny));
        var started = pipeline.Submit(Start());
        var blocked = pipeline.Submit(AgentPublish(agent, "pub-policy", started.State!.Revision));

        Assert.Equal("policy-deny", blocked.Rule);
        Assert.Equal("policy", blocked.RejectionCode);
        Assert.Empty(blocked.State!.Artifacts);
        Assert.Contains(EventTypes.CommandRejected, store.ExecutionEvents(new ExecutionId("exec-1")).Select(e => e.Type));

        var (open, _) = PolicyPipeline(new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.Allow));
        var running = open.Submit(Start());
        var published = open.Submit(AgentPublish(agent, "pub-clear", running.State!.Revision));
        Assert.True(published.Accepted, published.Message);
    }

    [Fact]
    public void ASecondModelCallIsRejectedWhenOneCallIsReserved()
    {
        var (pipeline, store) = BudgetPipeline(new ModelCallBudgetRule(1));
        var started = pipeline.Submit(Start());
        var first = pipeline.Submit(BeginCall("gather", "begin-gather", started.State!.Revision));

        Assert.True(first.Accepted, first.Message);
        Assert.Equal("budget-reserved", first.Trace.Single(t => t.Stage == AdmissionStage.Budget).Rule);
        Assert.Null(first.State!.ModelCalls.Single().Content);

        var second = pipeline.Submit(BeginCall("compose", "begin-compose", first.State.Revision));
        Assert.Equal("budget-exhausted", second.Rule);
        Assert.Equal("budget", second.RejectionCode);
        Assert.Single(second.State!.ModelCalls);
        Assert.Contains(EventTypes.CommandRejected, store.ExecutionEvents(new ExecutionId("exec-1")).Select(e => e.Type));
    }

    [Fact]
    public void TheSmallerModelCallLimitWinsAndAnUnreadableLimitDoesNotWiden()
    {
        var (tighter, _) = BudgetPipeline(new ModelCallBudgetRule(3), new ModelCallBudgetRule(0));
        var started = tighter.Submit(Start());
        var blocked = tighter.Submit(BeginCall("gather", "begin-zero", started.State!.Revision));
        Assert.Equal("budget-exhausted", blocked.Rule);
        Assert.Empty(blocked.State!.ModelCalls);

        var (unreadable, _) = BudgetPipeline(new ModelCallBudgetRule(5), new ModelCallBudgetRule(null));
        var running = unreadable.Submit(Start());
        var rejected = unreadable.Submit(BeginCall("gather", "begin-unread", running.State!.Revision));
        Assert.Equal("budget-unevaluable", rejected.Rule);
        Assert.Equal("budget", rejected.RejectionCode);
        Assert.Empty(rejected.State!.ModelCalls);
    }

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) BudgetPipeline(
        params ModelCallBudgetRule[] rules)
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Catalog(rules), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static CommandEnvelope BeginCall(string workItem, string key, long revision) =>
        Build(
            key,
            "exec-1",
            Acme,
            Operator,
            "cmd-" + key,
            revision,
            CommandTypes.BeginModelCall,
            1,
            new BeginModelCallPayload(workItem, "pinned-1", "model:" + workItem),
            target: null);

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) PolicyPipeline(
        AutonomyConstraint autonomy,
        params PolicyConstraint[] policies)
    {
        var agent = new PrincipalId("Summarizer");
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, new AdmissionCatalog(
            [Operator.Id, agent],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, agent, AdmissionActions.PublishArtifact),
            ],
            [autonomy],
            policies), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) AgentPipeline(params AutonomyConstraint[] rules)
    {
        var agent = new PrincipalId("Summarizer");
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, new AdmissionCatalog(
            [Operator.Id, agent],
            [
                new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
                new Grant(Acme, agent, AdmissionActions.PublishArtifact),
            ],
            rules), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static CommandEnvelope AgentPublish(Principal agent, string key, long revision) =>
        Build(key, "exec-1", Acme, agent, "cmd-" + key, revision, CommandTypes.PublishArtifact, 1,
            new PublishArtifactPayload("summarize", "Text", "pinned-1", "a short summary"), target: null);

    [Fact]
    public void PublishWithoutAGrantDoesNotRecordAnArtifact()
    {
        var (pipeline, store) = Harness();
        pipeline.Submit(Start());

        var denied = pipeline.Submit(Publish(key: "pub", revision: 1, issuer: Intruder));

        Assert.Equal("forbidden", denied.RejectionCode);
        Assert.Null(denied.State);
        Assert.Empty(store.FindExecution(new ExecutionId("exec-1"))!.Artifacts);
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
    }

    [Fact]
    public void CancelOfAMissingExecutionConflictsAfterPermission()
    {
        var (pipeline, _) = Harness();

        var result = pipeline.Submit(Cancel(key: "missing", execution: "nope", revision: 1));

        Assert.Equal(AdmissionStage.StateValidity, result.DecidingStage);
        Assert.Equal("execution-missing", result.Rule);
        Assert.Equal("conflict", result.RejectionCode);
        Assert.Null(result.State);
    }

    [Fact]
    public void UnknownIssuerIsUnauthenticatedAndDoesNotCreateAnExecution()
    {
        var (pipeline, store) = Harness();
        var stranger = new Principal(new PrincipalId("stranger"), CommandOrigin.Agent);

        var result = pipeline.Submit(Start(key: "x", issuer: stranger));

        Assert.Equal(AdmissionStage.Authentication, result.DecidingStage);
        Assert.Equal("unauthenticated", result.RejectionCode);
        Assert.Null(store.FindExecution(new ExecutionId("exec-1")));
        Assert.Single(store.TenantRejections(Acme));
    }

    [Fact]
    public void AMissingGrantLooksTheSameWhetherOrNotTheExecutionExists()
    {
        var (pipeline, store) = Harness();
        pipeline.Submit(Start());
        var before = store.FindExecution(new ExecutionId("exec-1"));

        var missing = pipeline.Submit(Cancel(key: "a", execution: "absent", revision: 1, issuer: Intruder));
        var present = pipeline.Submit(Cancel(key: "b", revision: 1, issuer: Intruder));

        Assert.Equal(AdmissionStage.Permission, missing.DecidingStage);
        Assert.Equal(missing.DecidingStage, present.DecidingStage);
        Assert.Equal(missing.Rule, present.Rule);
        Assert.Equal(missing.RejectionCode, present.RejectionCode);
        Assert.Equal(missing.Message, present.Message);
        Assert.Equal("forbidden", present.RejectionCode);
        Assert.Null(missing.State);
        Assert.Null(present.State);
        Assert.DoesNotContain("exec-1", present.Message, StringComparison.Ordinal);
        Assert.Equal(before, store.FindExecution(new ExecutionId("exec-1")));
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
    }

    [Fact]
    public void AGrantInOneTenantDoesNotAuthorizeAnother()
    {
        var (pipeline, store) = Harness();

        var result = pipeline.Submit(Start(tenant: new TenantId("nope"), execution: "exec-9"));

        Assert.Equal("forbidden", result.RejectionCode);
        Assert.Null(store.FindExecution(new ExecutionId("exec-9")));
    }

    [Fact]
    public void AnotherTenantsExecutionIsNotVisibleAndIsNotModified()
    {
        var (pipeline, store) = Harness();
        pipeline.Submit(Start());
        var before = store.FindExecution(new ExecutionId("exec-1"));
        var eventsBefore = store.ExecutionEvents(new ExecutionId("exec-1"));

        var cancel = pipeline.Submit(Cancel(tenant: Other, key: "cross-cancel", revision: 1));
        var start = pipeline.Submit(Start(tenant: Other, key: "cross-start"));

        Assert.Equal("execution-missing", cancel.Rule);
        Assert.Equal("execution-exists", start.Rule);
        Assert.Equal(before, store.FindExecution(new ExecutionId("exec-1")));
        Assert.Equal(eventsBefore.Select(e => e.Id), store.ExecutionEvents(new ExecutionId("exec-1")).Select(e => e.Id));
        Assert.DoesNotContain("acme", cancel.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acme", start.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public void InvalidEnvelopesAreRejectedWithoutAnExecution(CommandEnvelope command, string rule)
    {
        var (pipeline, store) = Harness();

        var result = pipeline.Submit(command);

        Assert.False(result.Accepted);
        Assert.Equal(AdmissionStage.Envelope, result.DecidingStage);
        Assert.Equal(rule, result.Rule);
        Assert.Equal("invalid", result.RejectionCode);
        Assert.Null(store.FindExecution(command.ExecutionId));
    }

    public static IEnumerable<object[]> InvalidCommands()
    {
        yield return [Start(type: "Explode"), "unknown-command-type"];
        yield return [Start(typeVersion: 2), "unknown-type-version"];
        yield return [Start(payload: new CancelExecutionPayload("no")), "payload-type-mismatch"];
        yield return [Start(application: ""), "application-name"];
        yield return [Start(application: new string('a', 257)), "field-too-long"];
        yield return [Start(application: new string('a', AdmissionPipeline.MaxPayloadChars + 1)), "payload-too-large"];
        yield return [Start(key: "  "), "bad-idempotency-key"];
        yield return [Start(revision: -1), "negative-revision"];
        yield return [Start(target: new SubjectRef(SubjectKinds.Execution, "somewhere-else")), "target-mismatch"];
        yield return [Start(tenant: new TenantId("")), "missing-identity"];
        yield return [Start(issuer: new Principal(new PrincipalId(""), CommandOrigin.System)), "missing-issuer"];
    }

    [Fact]
    public void ACommandWithNoTenantIsNotRecordedSoItCannotCollide()
    {
        var (pipeline, store) = Harness();
        var command = Start(tenant: new TenantId(""), key: "loose");

        pipeline.Submit(command);
        pipeline.Submit(command);

        Assert.Empty(store.TenantRejections(new TenantId("")));
    }

    [Fact]
    public void ConcurrentDuplicateKeysAdmitOnce()
    {
        var (pipeline, store) = Harness();
        var command = Start(key: "race");
        var results = new AdmissionResult[8];

        Parallel.For(0, results.Length, i => results[i] = pipeline.Submit(command));

        Assert.Equal(1, results.Count(r => r.Accepted && !r.Duplicate));
        Assert.Equal(7, results.Count(r => r.Duplicate));
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
    }

    [Fact]
    public void AStaleEpochCommitsNothingAndARetryCanSucceed()
    {
        var store = new InMemoryExecutionStore();
        var flipping = new FirstCommitGoesStale(store);
        var pipeline = new AdmissionPipeline(flipping, Catalog(), new FixedClock(When), new SequentialIds());

        var stale = pipeline.Submit(Start(key: "once"));
        var retried = pipeline.Submit(Start(key: "once"));

        Assert.Equal("stale-epoch", stale.Rule);
        Assert.Equal("conflict", stale.RejectionCode);
        Assert.False(stale.Accepted);
        Assert.True(retried.Accepted);
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
    }

    [Fact]
    public void TheStoreRejectsAStaleEpochAndAConflictingCreateWithoutWriting()
    {
        var store = new InMemoryExecutionStore();
        var epoch = store.Epoch;
        var first = store.Commit(epoch, CreateCommit("exec-1", "key-a"));
        store.AdvanceEpoch();
        var stale = store.Commit(epoch, CreateCommit("exec-2", "key-b"));
        var conflict = store.Commit(store.Epoch, CreateCommit("exec-1", "key-c"));

        Assert.Equal(CommitOutcomeKind.Committed, first.Kind);
        Assert.Equal(CommitOutcomeKind.StaleEpoch, stale.Kind);
        Assert.Equal(CommitOutcomeKind.Conflict, conflict.Kind);
        Assert.Null(store.FindExecution(new ExecutionId("exec-2")));
        Assert.Null(store.FindIdempotency(Acme, "key-c"));
        Assert.Single(store.ExecutionEvents(new ExecutionId("exec-1")));
    }

    private static CreateExecutionCommit CreateCommit(string execution, string key)
    {
        var id = new ExecutionId(execution);
        var pending = new PendingEvent(
            new EventId("evt-" + execution + key),
            EventTypes.ExecutionStarted,
            1,
            new SubjectRef(SubjectKinds.Execution, execution),
            Operator,
            new CorrelationId("corr"),
            "cmd",
            "{}",
            When);
        var record = new IdempotencyRecord(Acme, key, true, AdmissionStage.Apply, "applied", null, "Admitted.");
        return new CreateExecutionCommit(Acme, id, record, pending, "summarize");
    }

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness()
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Catalog(), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static AdmissionCatalog Catalog(IEnumerable<ModelCallBudgetRule>? modelCalls = null) => new(
        [Operator.Id, Intruder.Id],
        [
            new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.CancelExecution),
            new Grant(Other, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Other, Operator.Id, AdmissionActions.CancelExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
            new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
            new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
        ],
        modelCalls: modelCalls);

    private static CommandEnvelope Start(
        string key = "k1",
        string execution = "exec-1",
        TenantId? tenant = null,
        Principal? issuer = null,
        string application = "summarize",
        string commandId = "cmd-1",
        long? revision = null,
        string? type = null,
        int typeVersion = 1,
        CommandPayload? payload = null,
        SubjectRef? target = null) =>
        Build(
            key,
            execution,
            tenant ?? Acme,
            issuer ?? Operator,
            commandId,
            revision,
            type ?? CommandTypes.StartExecution,
            typeVersion,
            payload ?? new StartExecutionPayload(application),
            target);

    private static CommandEnvelope Publish(
        string key,
        long? revision,
        string content = "a short summary",
        string offering = "pinned-1",
        string workItem = "summarize",
        Principal? issuer = null,
        string commandId = "cmd-pub") =>
        Build(
            key,
            "exec-1",
            Acme,
            issuer ?? Operator,
            commandId,
            revision,
            CommandTypes.PublishArtifact,
            1,
            new PublishArtifactPayload(workItem, "Text", offering, content),
            target: null);

    private static CommandEnvelope Cancel(
        string key,
        string execution = "exec-1",
        TenantId? tenant = null,
        Principal? issuer = null,
        long? revision = null,
        string reason = "stop",
        string commandId = "cmd-cancel") =>
        Build(
            key,
            execution,
            tenant ?? Acme,
            issuer ?? Operator,
            commandId,
            revision,
            CommandTypes.CancelExecution,
            1,
            new CancelExecutionPayload(reason),
            target: null);

    private static CommandEnvelope StepCommand(string type, string key, long revision, CommandPayload payload) =>
        Build(key, "exec-1", Acme, Operator, "cmd-" + key, revision, type, 1, payload, target: null);

    private static CommandEnvelope Build(
        string key,
        string execution,
        TenantId tenant,
        Principal issuer,
        string commandId,
        long? revision,
        string type,
        int typeVersion,
        CommandPayload payload,
        SubjectRef? target) =>
        new(
            new CommandId(commandId),
            key,
            type,
            typeVersion,
            target ?? new SubjectRef(SubjectKinds.Execution, execution),
            revision,
            issuer,
            tenant,
            new ExecutionId(execution),
            new CorrelationId("corr-1"),
            null,
            payload);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class SequentialIds : IEventIdGenerator
    {
        private int _n;

        public EventId Next() => new($"evt-{++_n}");
    }

    /// <summary>The first commit observes a lease loss. The next commit uses the real store.</summary>
    private sealed class FirstCommitGoesStale(InMemoryExecutionStore inner) : IExecutionStore
    {
        private int _commits;

        public long Epoch => inner.Epoch;

        public ExecutionState? FindExecution(ExecutionId id) => inner.FindExecution(id);

        public IdempotencyRecord? FindIdempotency(TenantId tenant, string idempotencyKey) =>
            inner.FindIdempotency(tenant, idempotencyKey);

        public IReadOnlyList<EventEnvelope> ExecutionEvents(ExecutionId id) => inner.ExecutionEvents(id);

        public IReadOnlyList<EventEnvelope> TenantRejections(TenantId tenant) => inner.TenantRejections(tenant);

        public CommitOutcome Commit(long expectedEpoch, CommitRequest request)
        {
            if (Interlocked.Increment(ref _commits) == 1)
            {
                return new CommitOutcome(CommitOutcomeKind.StaleEpoch, null, null);
            }

            return inner.Commit(expectedEpoch, request);
        }
    }
}
