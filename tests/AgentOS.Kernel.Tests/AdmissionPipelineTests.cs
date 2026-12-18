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
    public async Task StartExecutionAdmitsAndRecordsOneEvent()
    {
        var (pipeline, store) = Harness();

        var result = await pipeline.SubmitAsync(Start());

        Assert.True(result.Accepted);
        Assert.False(result.Duplicate);
        Assert.Equal(AdmissionStage.Apply, result.DecidingStage);
        Assert.Equal("applied", result.Rule);
        Assert.Null(result.RejectionCode);
        Assert.Equal(ExecutionPhase.Running, result.State!.Phase);
        Assert.Equal(1, result.State.Revision);
        Assert.Equal("summarize", result.State.ApplicationName);

        var events = await store.ExecutionEventsAsync(new ExecutionId("exec-1"));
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
    public async Task StartStoresTheInputAndARepeatedStartCannotChangeIt()
    {
        var (pipeline, store) = Harness();

        var started = await pipeline.SubmitAsync(Start(payload: new StartExecutionPayload("summarize", "EU payments")));
        var repeated = await pipeline.SubmitAsync(Start(payload: new StartExecutionPayload("summarize", "something else")));

        Assert.Equal("EU payments", started.State!.Input);
        Assert.Contains("EU payments", (await store.ExecutionEventsAsync(new ExecutionId("exec-1")))[0].PayloadJson, StringComparison.Ordinal);
        Assert.True(repeated.Duplicate);
        Assert.Equal("EU payments", repeated.State!.Input);
    }

    [Fact]
    public async Task StartNeedsAnInputEvenIfEmpty()
    {
        var (pipeline, _) = Harness();

        var result = await pipeline.SubmitAsync(Start(payload: new StartExecutionPayload("summarize", null!)));

        Assert.Equal(AdmissionStage.Envelope, result.DecidingStage);
        Assert.Equal("input", result.Rule);
    }

    [Fact]
    public async Task DuplicateIdempotencyKeyReturnsTheEarlierDecisionAndWritesNothingNew()
    {
        var (pipeline, store) = Harness();
        var first = await pipeline.SubmitAsync(Start(key: "same"));

        var second = await pipeline.SubmitAsync(Start(key: "same", commandId: "cmd-2"));

        Assert.True(second.Duplicate);
        Assert.Equal(first.Accepted, second.Accepted);
        Assert.Equal(first.DecidingStage, second.DecidingStage);
        Assert.Equal(first.Rule, second.Rule);
        Assert.Equal(first.Message, second.Message);
        Assert.Equal(AdmissionStage.Deduplication, Assert.Single(second.Trace).Stage);
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task ARepeatedStartWithAnotherExecutionIdReturnsTheOriginalExecution()
    {
        var (pipeline, store) = Harness();
        var first = await pipeline.SubmitAsync(Start(key: "same", execution: "exec-1"));

        var second = await pipeline.SubmitAsync(Start(key: "same", commandId: "cmd-2", execution: "exec-other"));

        Assert.True(second.Accepted);
        Assert.True(second.Duplicate);
        Assert.Equal("exec-1", second.State!.Id.Value);
        Assert.Equal(first.State!.Input, second.State.Input);
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-other")));
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task TheSameKeyInAnotherTenantIsADifferentCommand()
    {
        var (pipeline, store) = Harness();

        Assert.True((await pipeline.SubmitAsync(Start(key: "same"))).Accepted);
        Assert.True((await pipeline.SubmitAsync(Start(key: "same", tenant: Other, execution: "exec-2"))).Accepted);

        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-2")));
    }

    [Fact]
    public async Task StartingAnExistingExecutionIsAConflictAndStaysIdempotent()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start(key: "first"));

        var conflict = await pipeline.SubmitAsync(Start(key: "second"));
        var replay = await pipeline.SubmitAsync(Start(key: "second", commandId: "cmd-9"));

        Assert.False(conflict.Accepted);
        Assert.Equal(AdmissionStage.StateValidity, conflict.DecidingStage);
        Assert.Equal("execution-exists", conflict.Rule);
        Assert.Equal("conflict", conflict.RejectionCode);
        Assert.Equal(ExecutionPhase.Running, conflict.State!.Phase);
        Assert.Equal(2, conflict.State.Revision);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.CommandRejected },
            (await store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Select(e => e.Type).ToArray());

        Assert.True(replay.Duplicate);
        Assert.Equal(conflict.Message, replay.Message);
        Assert.Equal(2, (await store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Count);
    }

    [Fact]
    public async Task CancelRequiresTheCurrentRevisionThenStopsTheExecution()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());
        var id = new ExecutionId("exec-1");

        var missingRevision = await pipeline.SubmitAsync(Cancel(key: "no-rev"));
        Assert.Equal("revision-required", missingRevision.Rule);
        Assert.Equal(2, missingRevision.State!.Revision);

        // A stale revision is a lost race, not a decision: it writes nothing and shows the current revision.
        var wrongRevision = await pipeline.SubmitAsync(Cancel(key: "wrong-rev", revision: 1));
        Assert.Equal("revision-mismatch", wrongRevision.Rule);
        Assert.True(wrongRevision.IsRetryableConflict);
        Assert.Equal(2, wrongRevision.State!.Revision);

        var cancelled = await pipeline.SubmitAsync(Cancel(key: "stop", revision: 2, reason: "caller asked"));
        Assert.True(cancelled.Accepted);
        Assert.Equal(ExecutionPhase.Cancelled, cancelled.State!.Phase);
        Assert.Equal(3, cancelled.State.Revision);

        var events = await store.ExecutionEventsAsync(id);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.CommandRejected, EventTypes.ExecutionCancelled },
            events.Select(e => e.Type).ToArray());
        Assert.Equal(Enumerable.Range(1, 3).Select(n => (long)n), events.Select(e => e.Sequence));
        Assert.Contains("caller asked", events[^1].PayloadJson, StringComparison.Ordinal);

        var again = await pipeline.SubmitAsync(Cancel(key: "again", revision: 3));
        Assert.Equal("phase-disallows", again.Rule);
        Assert.Equal(ExecutionPhase.Cancelled, (await store.FindExecutionAsync(id))!.Phase);
    }

    [Fact]
    public async Task CompleteExecutionEndsTheExecutionAndStopsLaterWork()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());
        var id = new ExecutionId("exec-1");

        var completed = await pipeline.SubmitAsync(StepCommand(CommandTypes.CompleteExecution, "done", 1, new CompleteExecutionPayload()));

        Assert.True(completed.Accepted, completed.Message);
        Assert.Equal(ExecutionPhase.Completed, completed.State!.Phase);
        Assert.Equal(EventTypes.ExecutionCompleted, (await store.ExecutionEventsAsync(id))[^1].Type);

        var later = await pipeline.SubmitAsync(StepCommand(CommandTypes.BeginStep, "late-step", 2, new BeginStepPayload("summarize", 1)));
        Assert.Equal("phase-disallows", later.Rule);
        var cancel = await pipeline.SubmitAsync(Cancel(key: "late-cancel", revision: later.State!.Revision));
        Assert.Equal("phase-disallows", cancel.Rule);
    }

    [Fact]
    public async Task FailExecutionEndsTheExecutionEvenWithAnOpenStep()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());
        var id = new ExecutionId("exec-1");
        var opened = await pipeline.SubmitAsync(StepCommand(CommandTypes.BeginStep, "step", 1, new BeginStepPayload("summarize", 1)));

        var failed = await pipeline.SubmitAsync(StepCommand(CommandTypes.FailExecution, "fail", opened.State!.Revision, new FailExecutionPayload("refused")));

        Assert.True(failed.Accepted, failed.Message);
        Assert.Equal(ExecutionPhase.Failed, failed.State!.Phase);
        Assert.Null(Assert.Single(failed.State.Steps).Outcome);
        var last = (await store.ExecutionEventsAsync(id))[^1];
        Assert.Equal(EventTypes.ExecutionFailed, last.Type);
        Assert.Contains("refused", last.PayloadJson, StringComparison.Ordinal);

        var complete = await pipeline.SubmitAsync(StepCommand(CommandTypes.CompleteExecution, "done", failed.State.Revision, new CompleteExecutionPayload()));
        Assert.Equal("phase-disallows", complete.Rule);
    }

    [Fact]
    public async Task FailExecutionNeedsAReason()
    {
        var (pipeline, _) = Harness();
        await pipeline.SubmitAsync(Start());

        var result = await pipeline.SubmitAsync(StepCommand(CommandTypes.FailExecution, "fail", 1, new FailExecutionPayload(" ")));

        Assert.Equal(AdmissionStage.Envelope, result.DecidingStage);
        Assert.Equal("reason", result.Rule);
    }

    [Fact]
    public async Task CompleteExecutionWaitsForOpenStepsAndModelCalls()
    {
        var (pipeline, _) = Harness();
        await pipeline.SubmitAsync(Start());
        var opened = await pipeline.SubmitAsync(StepCommand(CommandTypes.BeginStep, "step", 1, new BeginStepPayload("summarize", 1)));

        var early = await pipeline.SubmitAsync(StepCommand(CommandTypes.CompleteExecution, "done-early", opened.State!.Revision, new CompleteExecutionPayload()));
        Assert.False(early.Accepted);
        Assert.Equal("step-open", early.Rule);

        var (callPipeline, _) = Harness();
        await callPipeline.SubmitAsync(Start());
        var called = await callPipeline.SubmitAsync(BeginCall("summarize", "call", 1));
        Assert.True(called.Accepted, called.Message);
        var pending = await callPipeline.SubmitAsync(StepCommand(CommandTypes.CompleteExecution, "done-call", called.State!.Revision, new CompleteExecutionPayload()));
        Assert.Equal("model-call-open", pending.Rule);
    }

    [Fact]
    public async Task AFailedModelCallIsCountedOnceAndInOrderUntilTheCallAnswers()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());
        var called = await pipeline.SubmitAsync(BeginCall("summarize", "call", 1));

        var first = await pipeline.SubmitAsync(Failure("fail-1", called.State!.Revision, attempt: 1));
        Assert.True(first.Accepted, first.Message);
        Assert.Equal(1, first.State!.ModelCalls.Single().FailedAttempts);
        Assert.Equal("provider is down", first.State.ModelCalls.Single().LastFailure);
        Assert.Equal(EventTypes.ModelCallFailed, (await store.ExecutionEventsAsync(new ExecutionId("exec-1")))[^1].Type);

        var resent = await pipeline.SubmitAsync(Failure("fail-1", called.State.Revision, attempt: 1));
        Assert.True(resent.Duplicate);
        Assert.Equal(1, (await store.FindExecutionAsync(new ExecutionId("exec-1")))!.ModelCalls.Single().FailedAttempts);

        var skipped = await pipeline.SubmitAsync(Failure("fail-3", first.State.Revision, attempt: 3));
        Assert.False(skipped.Accepted);
        Assert.Equal("attempt-out-of-order", skipped.Rule);

        // The rejection above was recorded on the execution, so its revision moved on.
        var current = (await store.FindExecutionAsync(new ExecutionId("exec-1")))!.Revision;
        var answered = await pipeline.SubmitAsync(StepCommand(
            CommandTypes.CompleteModelCall, "answer", current, new CompleteModelCallPayload("summarize", "pinned-1", "a summary")));
        Assert.True(answered.Accepted, answered.Message);
        var late = await pipeline.SubmitAsync(Failure("fail-2", answered.State!.Revision, attempt: 2));
        Assert.False(late.Accepted);
        Assert.Equal("model-call-completed", late.Rule);
    }

    [Fact]
    public async Task AFailureNeedsAJournaledCallAndAnAttemptFromOne()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());

        var noCall = await pipeline.SubmitAsync(Failure("fail-none", started.State!.Revision, attempt: 1));
        Assert.Equal("model-call-missing", noCall.Rule);

        var zero = await pipeline.SubmitAsync(Failure("fail-zero", started.State.Revision, attempt: 0));
        Assert.Equal("attempt", zero.Rule);
    }

    private static CommandEnvelope Failure(string key, long revision, int attempt) =>
        StepCommand(CommandTypes.RecordModelCallFailure, key, revision, new RecordModelCallFailurePayload("summarize", "pinned-1", attempt, "provider is down"));

    [Fact]
    public async Task AStaleRevisionDoesNotUseUpTheIdempotencyKey()
    {
        // Recovery re-issues a command with the same key (Runtime §10). A stale expected
        // revision is a concurrency conflict, not a decision, so the retry must still apply.
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());

        var stale = await pipeline.SubmitAsync(Cancel(key: "stop", revision: 9));
        Assert.Equal("revision-mismatch", stale.Rule);
        Assert.Null(await store.FindIdempotencyAsync(Acme, "stop"));

        var retried = await pipeline.SubmitAsync(Cancel(key: "stop", revision: stale.State!.Revision));

        Assert.True(retried.Accepted, retried.Message);
        Assert.False(retried.Duplicate);
        Assert.Equal(ExecutionPhase.Cancelled, retried.State!.Phase);
    }

    [Fact]
    public async Task ADecidedRejectionStillUsesUpTheIdempotencyKey()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());

        var missing = await pipeline.SubmitAsync(Cancel(key: "stop"));
        Assert.Equal("revision-required", missing.Rule);

        var replay = await pipeline.SubmitAsync(Cancel(key: "stop", revision: missing.State!.Revision));

        Assert.True(replay.Duplicate);
        Assert.False(replay.Accepted);
        Assert.Equal("revision-required", replay.Rule);
    }

    [Fact]
    public async Task PublishArtifactRecordsThePinnedOfferingAndRejectsASecondWrite()
    {
        var (pipeline, store) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var id = new ExecutionId("exec-1");

        var published = await pipeline.SubmitAsync(Publish(key: "pub", revision: started.State!.Revision, content: "a short summary", offering: "pinned-1"));

        Assert.True(published.Accepted);
        var artifact = Assert.Single(published.State!.Artifacts);
        Assert.Equal("summarize", artifact.WorkItemName);
        Assert.Equal("Text", artifact.ArtifactType);
        Assert.Equal("pinned-1", artifact.OfferingId);
        Assert.Equal("a short summary", artifact.Content);
        Assert.Equal(2, published.State.Revision);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.ArtifactPublished },
            (await store.ExecutionEventsAsync(id)).Select(e => e.Type).ToArray());
        Assert.Contains("pinned-1", (await store.ExecutionEventsAsync(id))[1].PayloadJson, StringComparison.Ordinal);

        var replay = await pipeline.SubmitAsync(Publish(key: "pub", revision: 2, commandId: "cmd-replay"));
        Assert.True(replay.Duplicate);
        Assert.Single((await store.FindExecutionAsync(id))!.Artifacts);

        var second = await pipeline.SubmitAsync(Publish(key: "pub-2", revision: 2, content: "other"));
        Assert.Equal("artifact-exists", second.Rule);
        Assert.Single((await store.FindExecutionAsync(id))!.Artifacts);

        var cancelled = await pipeline.SubmitAsync(Cancel(key: "stop", revision: second.State!.Revision));
        Assert.True(cancelled.Accepted);
        Assert.Single(cancelled.State!.Artifacts);

        var afterStop = await pipeline.SubmitAsync(Publish(key: "pub-3", revision: cancelled.State.Revision));
        Assert.Equal("phase-disallows", afterStop.Rule);
    }

    [Fact]
    public async Task AStepCompletesOnlyAfterItsArtifactIsPublished()
    {
        var (pipeline, store) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var id = new ExecutionId("exec-1");

        var missing = await pipeline.SubmitAsync(StepCommand(CommandTypes.CompleteStep, "complete-missing", started.State!.Revision, new CompleteStepPayload("summarize")));
        Assert.Equal("step-missing", missing.Rule);

        var opened = await pipeline.SubmitAsync(StepCommand(CommandTypes.BeginStep, "begin", missing.State!.Revision, new BeginStepPayload("summarize", 1)));
        Assert.True(opened.Accepted, opened.Message);
        Assert.Null(Assert.Single(opened.State!.Steps).Outcome);

        var early = await pipeline.SubmitAsync(StepCommand(CommandTypes.CompleteStep, "complete-early", opened.State.Revision, new CompleteStepPayload("summarize")));
        Assert.Equal("artifact-missing", early.Rule);

        var published = await pipeline.SubmitAsync(Publish(key: "pub", revision: early.State!.Revision));
        Assert.True(published.Accepted, published.Message);

        var closed = await pipeline.SubmitAsync(StepCommand(CommandTypes.CompleteStep, "complete", published.State!.Revision, new CompleteStepPayload("summarize")));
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
            (await store.ExecutionEventsAsync(id)).Select(e => e.Type).ToArray());

        var again = await pipeline.SubmitAsync(StepCommand(CommandTypes.BeginStep, "begin-again", closed.State.Revision, new BeginStepPayload("summarize", 1)));
        Assert.Equal("step-exists", again.Rule);
    }

    [Fact]
    public async Task AnAgentPublishIsDeniedUnlessAutonomyAllowsIt()
    {
        var agent = new Principal(new PrincipalId("Summarizer"), CommandOrigin.Agent);
        var (denied, deniedStore) = AgentPipeline();
        var started = await denied.SubmitAsync(Start());
        var blocked = await denied.SubmitAsync(AgentPublish(agent, "pub-denied", started.State!.Revision));

        Assert.Equal("default-deny", blocked.Rule);
        Assert.Equal("autonomy", blocked.RejectionCode);
        Assert.Empty(blocked.State!.Artifacts);
        Assert.Contains(
            EventTypes.CommandRejected,
            (await deniedStore.ExecutionEventsAsync(new ExecutionId("exec-1"))).Select(e => e.Type));

        var (allowed, _) = AgentPipeline(new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow));
        var open = await allowed.SubmitAsync(Start());
        var published = await allowed.SubmitAsync(AgentPublish(agent, "pub-allowed", open.State!.Revision));
        Assert.True(published.Accepted, published.Message);
        Assert.Single(published.State!.Artifacts);

        var (conflicted, _) = AgentPipeline(
            new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Deny));
        var running = await conflicted.SubmitAsync(Start());
        var deniedByRule = await conflicted.SubmitAsync(AgentPublish(agent, "pub-deny", running.State!.Revision));
        Assert.Equal("autonomy-deny", deniedByRule.Rule);
        Assert.Empty(deniedByRule.State!.Artifacts);

        var (approval, _) = AgentPipeline(new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.RequireApproval));
        var waiting = await approval.SubmitAsync(Start());
        var parked = await approval.SubmitAsync(AgentPublish(agent, "pub-approval", waiting.State!.Revision));
        Assert.Equal("require-approval", parked.Rule);
        Assert.Empty(parked.State!.Artifacts);
    }

    [Fact]
    public async Task PolicyDenyRejectsAPublishThatAutonomyAllows()
    {
        var agent = new Principal(new PrincipalId("Summarizer"), CommandOrigin.Agent);
        var (pipeline, store) = PolicyPipeline(
            new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            new PolicyConstraint(AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            new PolicyConstraint(AdmissionActions.PublishArtifact, AutonomyVerdict.Deny));
        var started = await pipeline.SubmitAsync(Start());
        var blocked = await pipeline.SubmitAsync(AgentPublish(agent, "pub-policy", started.State!.Revision));

        Assert.Equal("policy-deny", blocked.Rule);
        Assert.Equal("policy", blocked.RejectionCode);
        Assert.Empty(blocked.State!.Artifacts);
        Assert.Contains(EventTypes.CommandRejected, (await store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Select(e => e.Type));

        var (open, _) = PolicyPipeline(new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow));
        var running = await open.SubmitAsync(Start());
        var published = await open.SubmitAsync(AgentPublish(agent, "pub-clear", running.State!.Revision));
        Assert.True(published.Accepted, published.Message);
    }

    [Fact]
    public async Task AutonomyIsCheckedUnderThePermissionKeyNotAnAolWord()
    {
        var agent = new Principal(new PrincipalId("Summarizer"), CommandOrigin.Agent);
        var (pipeline, _) = AgentPipeline(new AutonomyConstraint(agent.Id, "publish", AutonomyVerdict.Allow));
        var started = await pipeline.SubmitAsync(Start());

        var publish = await pipeline.SubmitAsync(AgentPublish(agent, "pub-word", started.State!.Revision));

        Assert.False(publish.Accepted);
        Assert.Equal("default-deny", publish.Rule);
    }

    [Fact]
    public async Task ASecondModelCallIsRejectedWhenOneCallIsReserved()
    {
        var (pipeline, store) = BudgetPipeline(new ModelCallBudgetRule(1));
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(BeginCall("gather", "begin-gather", started.State!.Revision));

        Assert.True(first.Accepted, first.Message);
        Assert.Equal("budget-reserved", first.Trace.Single(t => t.Stage == AdmissionStage.Budget).Rule);
        Assert.Null(first.State!.ModelCalls.Single().Content);

        var second = await pipeline.SubmitAsync(BeginCall("compose", "begin-compose", first.State.Revision));
        Assert.Equal("budget-exhausted", second.Rule);
        Assert.Equal("budget", second.RejectionCode);
        Assert.Single(second.State!.ModelCalls);
        Assert.Contains(EventTypes.CommandRejected, (await store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Select(e => e.Type));
    }

    [Fact]
    public async Task TheSmallerModelCallLimitWinsAndAnUnreadableLimitDoesNotWiden()
    {
        var (tighter, _) = BudgetPipeline(new ModelCallBudgetRule(3), new ModelCallBudgetRule(0));
        var started = await tighter.SubmitAsync(Start());
        var blocked = await tighter.SubmitAsync(BeginCall("gather", "begin-zero", started.State!.Revision));
        Assert.Equal("budget-exhausted", blocked.Rule);
        Assert.Empty(blocked.State!.ModelCalls);

        var (unreadable, _) = BudgetPipeline(new ModelCallBudgetRule(5), new ModelCallBudgetRule(null));
        var running = await unreadable.SubmitAsync(Start());
        var rejected = await unreadable.SubmitAsync(BeginCall("gather", "begin-unread", running.State!.Revision));
        Assert.Equal("budget-unevaluable", rejected.Rule);
        Assert.Equal("budget", rejected.RejectionCode);
        Assert.Empty(rejected.State!.ModelCalls);
    }

    [Fact]
    public async Task MoneyIsReservedBeforeTheCallAndSettledAtItsActualCost()
    {
        var (pipeline, _) = MoneyPipeline(new MoneyBudgetRule(1m));
        var started = await pipeline.SubmitAsync(Start());
        var missing = await pipeline.SubmitAsync(BeginCall("gather", "begin-none", started.State!.Revision));
        Assert.Equal("budget-unevaluable", missing.Rule);

        var first = await pipeline.SubmitAsync(BeginCall("gather", "begin-gather", missing.State!.Revision, 0.90m));
        Assert.True(first.Accepted, first.Message);
        Assert.Equal(0.90m, first.State!.ModelCalls.Single().ReservedUsd);
        Assert.Equal("money-reserved", first.Trace.Single(t => t.Stage == AdmissionStage.Budget && t.Rule == "money-reserved").Rule);

        var settled = await pipeline.SubmitAsync(CompleteCall("gather", "done-gather", first.State.Revision, 0.20m));
        Assert.True(settled.Accepted, settled.Message);
        Assert.Equal(0.20m, settled.State!.ModelCalls.Single().ActualUsd);

        var second = await pipeline.SubmitAsync(BeginCall("compose", "begin-compose", settled.State.Revision, 0.70m));
        Assert.True(second.Accepted, second.Message);

        var over = await pipeline.SubmitAsync(BeginCall("extra", "begin-extra", second.State!.Revision, 0.20m));
        Assert.Equal("money-exhausted", over.Rule);
        Assert.Equal(2, over.State!.ModelCalls.Count);
    }

    [Fact]
    public async Task ACallThatCostsMoreThanTheBudgetIsStillRecordedAndStopsTheNextCall()
    {
        var (pipeline, _) = MoneyPipeline(new MoneyBudgetRule(1m));
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(BeginCall("gather", "begin-gather", started.State!.Revision, 0.50m));

        var settled = await pipeline.SubmitAsync(CompleteCall("gather", "done-gather", first.State!.Revision, 1.25m));

        Assert.True(settled.Accepted, settled.Message);
        var call = settled.State!.ModelCalls.Single();
        Assert.Equal("a summary", call.Content);
        Assert.Equal(1.25m, call.ActualUsd);
        Assert.Contains(settled.Trace, t => t.Rule == "money-overrun");

        var next = await pipeline.SubmitAsync(BeginCall("compose", "begin-compose", settled.State.Revision, 0.01m));
        Assert.Equal("money-exhausted", next.Rule);
    }

    [Fact]
    public async Task TokensAreReservedBeforeTheCallAndSettledAtTheTokensUsed()
    {
        var (pipeline, _) = TokenPipeline(new TokenBudgetRule(100));
        var started = await pipeline.SubmitAsync(Start());
        var missing = await pipeline.SubmitAsync(BeginCall("gather", "begin-none", started.State!.Revision));
        Assert.Equal("budget-unevaluable", missing.Rule);

        var first = await pipeline.SubmitAsync(BeginCall("gather", "begin-gather", missing.State!.Revision, reserveTokens: 40));
        Assert.True(first.Accepted, first.Message);
        Assert.Equal(40, first.State!.ModelCalls.Single().ReservedTokens);
        Assert.Contains(first.Trace, trace => trace.Stage == AdmissionStage.Budget && trace.Rule == "tokens-reserved");

        var settled = await pipeline.SubmitAsync(CompleteCall("gather", "done-gather", first.State.Revision, 0m, actualTokens: 10));
        Assert.True(settled.Accepted, settled.Message);
        Assert.Equal(10, settled.State!.ModelCalls.Single().ActualTokens);
        Assert.Contains(settled.Trace, trace => trace.Rule == "tokens-settled");

        var second = await pipeline.SubmitAsync(BeginCall("compose", "begin-compose", settled.State.Revision, reserveTokens: 80));
        Assert.True(second.Accepted, second.Message);

        var over = await pipeline.SubmitAsync(BeginCall("extra", "begin-extra", second.State!.Revision, reserveTokens: 20));
        Assert.Equal("tokens-exhausted", over.Rule);
        Assert.Equal("budget", over.RejectionCode);
    }

    [Fact]
    public async Task UnknownTokenUsageKeepsTheWholeReservation()
    {
        var (pipeline, _) = TokenPipeline(new TokenBudgetRule(100));
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(BeginCall("gather", "begin-gather", started.State!.Revision, reserveTokens: 60));
        var settled = await pipeline.SubmitAsync(CompleteCall("gather", "done-gather", first.State!.Revision, 0m));

        Assert.True(settled.Accepted, settled.Message);
        Assert.Null(settled.State!.ModelCalls.Single().ActualTokens);
        Assert.Equal(60, settled.State.TokensCommitted());

        var next = await pipeline.SubmitAsync(BeginCall("compose", "begin-compose", settled.State.Revision, reserveTokens: 50));
        Assert.Equal("tokens-exhausted", next.Rule);
    }

    [Fact]
    public async Task ACallThatUsesMoreTokensThanTheBudgetIsStillRecordedAndStopsTheNextCall()
    {
        var (pipeline, _) = TokenPipeline(new TokenBudgetRule(100));
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(BeginCall("gather", "begin-gather", started.State!.Revision, reserveTokens: 40));
        var settled = await pipeline.SubmitAsync(CompleteCall("gather", "done-gather", first.State!.Revision, 0m, actualTokens: 120));

        Assert.True(settled.Accepted, settled.Message);
        Assert.Equal(120, settled.State!.ModelCalls.Single().ActualTokens);
        Assert.Contains(settled.Trace, trace => trace.Rule == "tokens-overrun");

        var next = await pipeline.SubmitAsync(BeginCall("compose", "begin-compose", settled.State.Revision, reserveTokens: 1));
        Assert.Equal("tokens-exhausted", next.Rule);
    }

    [Fact]
    public async Task AToolCallIsJournaledBeforeItIsSentAndItsAnswerIsRecorded()
    {
        var (pipeline, store) = Harness();
        var started = await pipeline.SubmitAsync(Start());

        var intent = await pipeline.SubmitAsync(InvokeCall("compose", "cap-1", "search:1", "read.external", started.State!.Revision));

        Assert.True(intent.Accepted);
        var journaled = Assert.Single(intent.State!.CapabilityCalls!);
        Assert.Equal("Search", journaled.Capability);
        Assert.Equal("read.external", journaled.EffectClass);
        Assert.Null(journaled.Status);

        var answer = await pipeline.SubmitAsync(AnswerCall("compose", "cap-2", "search:1", "Search", 200, "{\"hits\":2}", intent.State.Revision));

        Assert.True(answer.Accepted);
        var recorded = Assert.Single(answer.State!.CapabilityCalls!);
        Assert.Equal(200, recorded.Status);
        Assert.Equal("{\"hits\":2}", recorded.Body);
        var events = await store.ExecutionEventsAsync(new ExecutionId("exec-1"));
        Assert.Contains(events, e => e.Type == EventTypes.CapabilityInvocationRecorded);
        Assert.Contains(events, e => e.Type == EventTypes.CapabilityInvocationCompleted);
    }

    [Fact]
    public async Task ACapabilityCallKeyIsJournaledOnlyOnce()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(InvokeCall("compose", "cap-1", "search:1", "read.external", started.State!.Revision));

        var second = await pipeline.SubmitAsync(InvokeCall("compose", "cap-2", "search:1", "read.external", first.State!.Revision));

        Assert.False(second.Accepted);
        Assert.Equal("capability-call-exists", second.Rule);
    }

    [Fact]
    public async Task AnAnswerIsRecordedOnce()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var intent = await pipeline.SubmitAsync(InvokeCall("compose", "cap-1", "search:1", "read.external", started.State!.Revision));
        var answer = await pipeline.SubmitAsync(AnswerCall("compose", "cap-2", "search:1", "Search", 200, "first", intent.State!.Revision));

        var again = await pipeline.SubmitAsync(AnswerCall("compose", "cap-3", "search:1", "Search", 200, "second", answer.State!.Revision));

        Assert.False(again.Accepted);
        Assert.Equal("capability-call-completed", again.Rule);
    }

    [Fact]
    public async Task AnAnswerMustNameTheCapabilityItAnswers()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var intent = await pipeline.SubmitAsync(InvokeCall("compose", "cap-1", "search:1", "read.external", started.State!.Revision));

        var wrong = await pipeline.SubmitAsync(AnswerCall("compose", "cap-2", "search:1", "Publish", 200, "x", intent.State!.Revision));

        Assert.False(wrong.Accepted);
        Assert.Equal("capability-mismatch", wrong.Rule);
    }

    [Fact]
    public async Task AnAnswerWithoutAJournaledCallIsRefused()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());

        var orphan = await pipeline.SubmitAsync(AnswerCall("compose", "cap-2", "search:1", "Search", 200, "x", started.State!.Revision));

        Assert.False(orphan.Accepted);
        Assert.Equal("capability-call-missing", orphan.Rule);
    }

    [Fact]
    public async Task AnUnknownEffectClassIsRefusedBeforeItIsJournaled()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());

        var refused = await pipeline.SubmitAsync(InvokeCall("compose", "cap-1", "search:1", "wide.open", started.State!.Revision));

        Assert.False(refused.Accepted);
        Assert.Equal("effect-class", refused.Rule);
    }

    [Fact]
    public async Task ACallNeedsARunningExecution()
    {
        var (pipeline, _) = Harness();

        var result = await pipeline.SubmitAsync(InvokeCall("compose", "cap-1", "search:1", "read.external", null));

        Assert.False(result.Accepted);
        Assert.Equal("execution-missing", result.Rule);
    }

    private static CommandEnvelope InvokeCall(string workItem, string key, string callKey, string effect, long? revision) =>
        Build(key, "exec-1", Acme, Operator, "cmd-" + key, revision, CommandTypes.InvokeCapability, 1,
            new InvokeCapabilityPayload(workItem, "Search", effect, callKey), target: null);

    private static CommandEnvelope AnswerCall(string workItem, string key, string callKey, string capability, int status, string body, long revision) =>
        Build(key, "exec-1", Acme, Operator, "cmd-" + key, revision, CommandTypes.CompleteCapabilityInvocation, 1,
            new CompleteCapabilityInvocationPayload(workItem, capability, callKey, status, body), target: null);

    [Fact]
    public async Task ASecondTurnStartsOnlyAfterTheFirstTurnIsAnswered()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(TurnCall("compose", "turn-1", 1, started.State!.Revision));
        var answered = await pipeline.SubmitAsync(CompleteCall("compose", "answer-1", first.State!.Revision, null));

        var second = await pipeline.SubmitAsync(TurnCall("compose", "turn-2", 2, answered.State!.Revision));

        Assert.True(second.Accepted, second.Message);
        Assert.Equal([1, 2], second.State!.ModelCalls.Select(c => c.Turn).ToArray());
        Assert.Null(second.State.ModelCallOf("compose")!.Content);
    }

    [Fact]
    public async Task ANewTurnIsRefusedWhileTheLastOneHasNoAnswer()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(TurnCall("compose", "turn-1", 1, started.State!.Revision));

        var early = await pipeline.SubmitAsync(TurnCall("compose", "turn-2", 2, first.State!.Revision));

        Assert.False(early.Accepted);
        Assert.Equal("model-call-open", early.Rule);
    }

    [Fact]
    public async Task ATurnMustFollowTheTurnBeforeIt()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(TurnCall("compose", "turn-1", 1, started.State!.Revision));
        var answered = await pipeline.SubmitAsync(CompleteCall("compose", "answer-1", first.State!.Revision, null));

        var skipped = await pipeline.SubmitAsync(TurnCall("compose", "turn-3", 3, answered.State!.Revision));

        Assert.False(skipped.Accepted);
        Assert.Equal("turn-out-of-order", skipped.Rule);
    }

    [Fact]
    public async Task AnAlreadyJournaledTurnIsNotJournaledAgain()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(TurnCall("compose", "turn-1", 1, started.State!.Revision));

        var again = await pipeline.SubmitAsync(TurnCall("compose", "turn-1-again", 1, first.State!.Revision));

        Assert.False(again.Accepted);
        Assert.Equal("model-call-exists", again.Rule);
    }

    private static CommandEnvelope TurnCall(string workItem, string key, int turn, long revision) =>
        Build(
            key,
            "exec-1",
            Acme,
            Operator,
            "cmd-" + key,
            revision,
            CommandTypes.BeginModelCall,
            1,
            new BeginModelCallPayload(workItem, "pinned-1", "model:" + workItem + ":" + turn, Turn: turn),
            target: null);

    [Fact]
    public async Task ANewVersionAppendsAndItsHashIsTheHashOfItsContent()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(Publish("compose", "pub-1", 1, "first", started.State!.Revision));
        var second = await pipeline.SubmitAsync(Publish("compose", "pub-2", 2, "second", first.State!.Revision));

        Assert.True(second.Accepted, second.Message);
        var latest = second.State!.LatestArtifact("compose")!;
        Assert.Equal(2, latest.Version);
        Assert.Equal(ArtifactHash.Of("second"), latest.ContentHash);
        Assert.Equal(2, second.State.Artifacts.Count(artifact => artifact.WorkItemName == "compose"));
    }

    [Fact]
    public async Task AVersionThatSkipsANumberIsRefused()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(Publish("compose", "pub-1", 1, "first", started.State!.Revision));

        var skipped = await pipeline.SubmitAsync(Publish("compose", "pub-3", 3, "third", first.State!.Revision));

        Assert.False(skipped.Accepted);
        Assert.Equal("artifact-version-out-of-order", skipped.Rule);
    }

    [Fact]
    public async Task AVersionThatIsAlreadyPublishedIsRefused()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var first = await pipeline.SubmitAsync(Publish("compose", "pub-1", 1, "first", started.State!.Revision));

        var repeated = await pipeline.SubmitAsync(Publish("compose", "pub-1-again", 1, "again", first.State!.Revision));

        Assert.False(repeated.Accepted);
        Assert.Equal("artifact-exists", repeated.Rule);
    }

    [Fact]
    public async Task AModelCallMayReadOnlyTheVersionAndHashThatArePublished()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var published = await pipeline.SubmitAsync(Publish("gather", "pub-gather", 1, "findings [c1].", started.State!.Revision));
        var read = new ArtifactReference("gather", 1, ArtifactHash.Of("findings [c1]."));

        var call = await pipeline.SubmitAsync(InputCall("call", published.State!.Revision, read));

        Assert.True(call.Accepted, call.Message);
        Assert.Equal(new[] { read }, call.State!.ModelCallOf("compose")!.Inputs);
    }

    [Fact]
    public async Task AModelCallReadingAHashThatIsNotPublishedIsRefused()
    {
        var (pipeline, _) = Harness();
        var started = await pipeline.SubmitAsync(Start());
        var published = await pipeline.SubmitAsync(Publish("gather", "pub-gather", 1, "findings [c1].", started.State!.Revision));
        var wrong = new ArtifactReference("gather", 1, ArtifactHash.Of("something else"));

        var refused = await pipeline.SubmitAsync(InputCall("call", published.State!.Revision, wrong));

        Assert.False(refused.Accepted);
        Assert.Equal("input-mismatch", refused.Rule);
    }

    [Fact]
    public void AStoredArtifactWhoseContentNoLongerMatchesItsHashIsNotUsed()
    {
        var changed = new PublishedArtifact("gather", "Brief", "pinned-1", "edited", 1, ArtifactHash.Of("original"));

        Assert.Throws<ArtifactIntegrityException>(() => ArtifactHash.Verify(changed));
    }

    private static CommandEnvelope Publish(string workItem, string key, int version, string content, long revision) =>
        Build(key, "exec-1", Acme, Operator, "cmd-" + key, revision, CommandTypes.PublishArtifact, 1,
            new PublishArtifactPayload(workItem, "Brief", "pinned-1", content, version), target: null);

    private static CommandEnvelope InputCall(string key, long revision, ArtifactReference input) =>
        Build(key, "exec-1", Acme, Operator, "cmd-" + key, revision, CommandTypes.BeginModelCall, 1,
            new BeginModelCallPayload("compose", "pinned-1", "model:compose:" + key, Inputs: [input]), target: null);

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) MoneyPipeline(params MoneyBudgetRule[] rules)
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Catalog(money: rules), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) TokenPipeline(params TokenBudgetRule[] rules)
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Catalog(tokens: rules), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) BudgetPipeline(
        params ModelCallBudgetRule[] rules)
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Catalog(rules), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static CommandEnvelope BeginCall(string workItem, string key, long revision, decimal? reserveUsd = null, long? reserveTokens = null) =>
        Build(
            key,
            "exec-1",
            Acme,
            Operator,
            "cmd-" + key,
            revision,
            CommandTypes.BeginModelCall,
            1,
            new BeginModelCallPayload(workItem, "pinned-1", "model:" + workItem, reserveUsd, ReserveTokens: reserveTokens),
            target: null);

    private static CommandEnvelope CompleteCall(string workItem, string key, long revision, decimal? actualUsd, long? actualTokens = null) =>
        Build(
            key,
            "exec-1",
            Acme,
            Operator,
            "cmd-" + key,
            revision,
            CommandTypes.CompleteModelCall,
            1,
            new CompleteModelCallPayload(workItem, "pinned-1", "a summary", actualUsd, ActualTokens: actualTokens),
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
    public async Task PublishWithoutAGrantDoesNotRecordAnArtifact()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());

        var denied = await pipeline.SubmitAsync(Publish(key: "pub", revision: 1, issuer: Intruder));

        Assert.Equal("forbidden", denied.RejectionCode);
        Assert.Null(denied.State);
        Assert.Empty((await store.FindExecutionAsync(new ExecutionId("exec-1")))!.Artifacts);
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task CancelOfAMissingExecutionConflictsAfterPermission()
    {
        var (pipeline, _) = Harness();

        var result = await pipeline.SubmitAsync(Cancel(key: "missing", execution: "nope", revision: 1));

        Assert.Equal(AdmissionStage.StateValidity, result.DecidingStage);
        Assert.Equal("execution-missing", result.Rule);
        Assert.Equal("conflict", result.RejectionCode);
        Assert.Null(result.State);
    }

    [Fact]
    public async Task UnknownIssuerIsUnauthenticatedAndDoesNotCreateAnExecution()
    {
        var (pipeline, store) = Harness();
        var stranger = new Principal(new PrincipalId("stranger"), CommandOrigin.Agent);

        var result = await pipeline.SubmitAsync(Start(key: "x", issuer: stranger));

        Assert.Equal(AdmissionStage.Authentication, result.DecidingStage);
        Assert.Equal("unauthenticated", result.RejectionCode);
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-1")));
        Assert.Single(await store.TenantRejectionsAsync(Acme));
    }

    [Fact]
    public async Task AMissingGrantLooksTheSameWhetherOrNotTheExecutionExists()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());
        var before = await store.FindExecutionAsync(new ExecutionId("exec-1"));

        var missing = await pipeline.SubmitAsync(Cancel(key: "a", execution: "absent", revision: 1, issuer: Intruder));
        var present = await pipeline.SubmitAsync(Cancel(key: "b", revision: 1, issuer: Intruder));

        Assert.Equal(AdmissionStage.Permission, missing.DecidingStage);
        Assert.Equal(missing.DecidingStage, present.DecidingStage);
        Assert.Equal(missing.Rule, present.Rule);
        Assert.Equal(missing.RejectionCode, present.RejectionCode);
        Assert.Equal(missing.Message, present.Message);
        Assert.Equal("forbidden", present.RejectionCode);
        Assert.Null(missing.State);
        Assert.Null(present.State);
        Assert.DoesNotContain("exec-1", present.Message, StringComparison.Ordinal);
        Assert.Equal(before, await store.FindExecutionAsync(new ExecutionId("exec-1")));
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task AGrantInOneTenantDoesNotAuthorizeAnother()
    {
        var (pipeline, store) = Harness();

        var result = await pipeline.SubmitAsync(Start(tenant: new TenantId("nope"), execution: "exec-9"));

        Assert.Equal("forbidden", result.RejectionCode);
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-9")));
    }

    [Fact]
    public async Task AnotherTenantsExecutionIsNotVisibleAndIsNotModified()
    {
        var (pipeline, store) = Harness();
        await pipeline.SubmitAsync(Start());
        var before = await store.FindExecutionAsync(new ExecutionId("exec-1"));
        var eventsBefore = await store.ExecutionEventsAsync(new ExecutionId("exec-1"));

        var cancel = await pipeline.SubmitAsync(Cancel(tenant: Other, key: "cross-cancel", revision: 1));
        var start = await pipeline.SubmitAsync(Start(tenant: Other, key: "cross-start"));

        Assert.Equal("execution-missing", cancel.Rule);
        Assert.Equal("execution-exists", start.Rule);
        Assert.Equal(before, await store.FindExecutionAsync(new ExecutionId("exec-1")));
        Assert.Equal(eventsBefore.Select(e => e.Id), (await store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Select(e => e.Id));
        Assert.DoesNotContain("acme", cancel.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acme", start.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public async Task InvalidEnvelopesAreRejectedWithoutAnExecution(CommandEnvelope command, string rule)
    {
        var (pipeline, store) = Harness();

        var result = await pipeline.SubmitAsync(command);

        Assert.False(result.Accepted);
        Assert.Equal(AdmissionStage.Envelope, result.DecidingStage);
        Assert.Equal(rule, result.Rule);
        Assert.Equal("invalid", result.RejectionCode);
        Assert.Null(await store.FindExecutionAsync(command.ExecutionId));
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
    public async Task ACommandWithNoTenantIsNotRecordedSoItCannotCollide()
    {
        var (pipeline, store) = Harness();
        var command = Start(tenant: new TenantId(""), key: "loose");

        await pipeline.SubmitAsync(command);
        await pipeline.SubmitAsync(command);

        Assert.Empty(await store.TenantRejectionsAsync(new TenantId("")));
    }

    [Fact]
    public async Task ConcurrentDuplicateKeysAdmitOnce()
    {
        var (pipeline, store) = Harness();
        var command = Start(key: "race");
        var results = new AdmissionResult[8];

        var submitted = await Task.WhenAll(results.Select(_ => Task.Run(() => pipeline.SubmitAsync(command))));
        submitted.CopyTo(results, 0);

        Assert.Equal(1, results.Count(r => r.Accepted && !r.Duplicate));
        Assert.Equal(7, results.Count(r => r.Duplicate));
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task AStaleEpochCommitsNothingAndARetryCanSucceed()
    {
        var store = new InMemoryExecutionStore();
        var flipping = new FirstCommitGoesStale(store);
        var pipeline = new AdmissionPipeline(flipping, Catalog(), new FixedClock(When), new SequentialIds());

        var stale = await pipeline.SubmitAsync(Start(key: "once"));
        var retried = await pipeline.SubmitAsync(Start(key: "once"));

        Assert.Equal("stale-epoch", stale.Rule);
        Assert.Equal("conflict", stale.RejectionCode);
        Assert.False(stale.Accepted);
        Assert.True(retried.Accepted);
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task TheStoreRejectsAStaleEpochAndAConflictingCreateWithoutWriting()
    {
        var store = new InMemoryExecutionStore();
        var epoch = await store.GetEpochAsync();
        var first = await store.CommitAsync(epoch, CreateCommit("exec-1", "key-a"));
        store.AdvanceEpoch();
        var stale = await store.CommitAsync(epoch, CreateCommit("exec-2", "key-b"));
        var conflict = await store.CommitAsync(await store.GetEpochAsync(), CreateCommit("exec-1", "key-c"));

        Assert.Equal(CommitOutcomeKind.Committed, first.Kind);
        Assert.Equal(CommitOutcomeKind.StaleEpoch, stale.Kind);
        Assert.Equal(CommitOutcomeKind.Conflict, conflict.Kind);
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-2")));
        Assert.Null(await store.FindIdempotencyAsync(Acme, "key-c"));
        Assert.Single(await store.ExecutionEventsAsync(new ExecutionId("exec-1")));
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
        var record = new IdempotencyRecord(Acme, key, true, AdmissionStage.Apply, "applied", null, "Admitted.", id);
        return new CreateExecutionCommit(Acme, id, record, pending, "summarize", "");
    }

    private static (AdmissionPipeline Pipeline, InMemoryExecutionStore Store) Harness()
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Catalog(), new FixedClock(When), new SequentialIds());
        return (pipeline, store);
    }

    private static AdmissionCatalog Catalog(IEnumerable<ModelCallBudgetRule>? modelCalls = null, IEnumerable<MoneyBudgetRule>? money = null, IEnumerable<TokenBudgetRule>? tokens = null) => new(
        [Operator.Id, Intruder.Id],
        [
            new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.CancelExecution),
            new Grant(Other, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Other, Operator.Id, AdmissionActions.CancelExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.PublishArtifact),
            new Grant(Acme, Operator.Id, AdmissionActions.ModelCall),
            new Grant(Acme, Operator.Id, AdmissionActions.RecordStep),
            new Grant(Acme, Operator.Id, AdmissionActions.CompleteExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.FailExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.CapabilityInvoke),
        ],
        modelCalls: modelCalls,
        money: money,
        tokens: tokens);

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

        public Task<long> GetEpochAsync(CancellationToken cancellationToken = default) => inner.GetEpochAsync(cancellationToken);

        public Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) =>
            inner.FindExecutionAsync(id, cancellationToken);

        public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.FindIdempotencyAsync(tenant, idempotencyKey, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            inner.ExecutionEventsAsync(id, afterSequence, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
            inner.TenantRejectionsAsync(tenant, cancellationToken);

        public Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _commits) == 1)
            {
                return Task.FromResult(new CommitOutcome(CommitOutcomeKind.StaleEpoch, null, null));
            }

            return inner.CommitAsync(expectedEpoch, request, cancellationToken);
        }
    }
}
