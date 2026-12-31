using AgentOS.Abstractions;
using AgentOS.EventFabric;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// Acceptance tests for AOL reaction dispatch (ADR-0047, requirement AOS-REQ-REACTIONS-RUNTIME):
/// AC-1 general dispatcher, AC-2 idempotency key & duplicate delivery, AC-3 reactor principal &
/// policy refusal, AC-4 true/false/un-evaluable guards, AC-5 per-command deployment warnings,
/// plus resume idempotency and cycle bounding.
/// </summary>
public sealed class ReactionDispatcherTests
{
    private static readonly TenantId Tenant = new("acme");
    private static readonly Principal Host = new(new PrincipalId("runtime"), CommandOrigin.System);

    private static string AppSource(
        string reactions,
        string? policy = null,
        string? warnAt = "warn at 80%",
        string? extraProfiles = null) =>
        $$"""
        module acme.reactions.suite

        artifact Findings { body: Text }
        artifact Report { body: Text }

        capability Gather(topic: Text) -> Findings { effects none }
        capability Write(findings: Findings) -> Report { effects none }

        agent Researcher {
          role "Gather notes."
          provides Gather
          autonomy {
            allow call
            allow publish
          }
        }

        agent Writer {
          role "Write a report."
          provides Write
          profile fast {
            model { require tier >= standard }
          }
          {{extraProfiles ?? ""}}
          autonomy {
            allow call
            allow publish
          }
        }

        application ReactionApp {
          input topic: Text

          budget {
            money <= 10 USD
            {{warnAt ?? ""}}
          }

          {{(policy is null ? "" : $"policy Guard {{\n  {policy}\n}}")}}

          objective Produce achievement {
            work gather = Gather(topic) by Researcher
            work compose = Write(gather.output) by Writer
            outcome report = compose.output
          }

          {{reactions}}
        }
        """;

    private static Deployment Compile(string source)
    {
        var compilation = Deployment.Compile(source, Tenant, Host, callers: []);
        Assert.False(compilation.Diagnostics.HasErrors, string.Join('\n', compilation.Diagnostics.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(compilation.Deployment);
        return compilation.Deployment!;
    }

    private static IReadOnlyDictionary<(string Agent, string Profile), string> FastMapping =>
        new Dictionary<(string, string), string> { [("Writer", "fast")] = "fast-1" };

    // AC-1: 'on Budget.ThresholdReached { switch Writer to profile fast }' runs through the general dispatcher and switches the profile.
    [Fact]
    public async Task BudgetThresholdReactionSwitchesProfileThroughGeneralDispatcher()
    {
        var deployment = Compile(AppSource("""
            on Budget.ThresholdReached {
              switch Writer to profile fast
            }
            """));
        Assert.Empty(deployment.Warnings);

        var store = new InMemoryExecutionStore();
        var gateway = new ScriptedPricedGateway(8.50m, 0.25m);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-ac1-threshold");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr-ac1"),
            deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping),
            "EU payments",
            reactions: deployment.Reactions);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["pinned-1", "fast-1"], gateway.Offerings.ToArray());
        Assert.Equal("fast", result.State!.ProfileOf("Writer"));

        var reaction = Assert.Single(deployment.Reactions);
        var events = await store.ExecutionEventsAsync(executionId);
        var thresholdEvent = Assert.Single(events, e => e.Type == EventTypes.BudgetThresholdReached);
        var switchedEvent = Assert.Single(events, e => e.Type == EventTypes.AgentProfileSwitched);
        Assert.Equal(Deployment.Reactor("ReactionApp"), switchedEvent.Actor);
        Assert.Equal(CommandOrigin.Application, switchedEvent.Actor.Origin);
        Assert.Equal(ReactionDispatcher.IdempotencyKey(reaction.Id, 1, thresholdEvent.Id), switchedEvent.CausationId);
    }

    // AC-1 (general dispatcher): reactions on arbitrary events and family wildcards run without hard-coding.
    [Fact]
    public async Task GeneralDispatcherRunsWildcardAndCancelReactions()
    {
        var switchDeployment = Compile(AppSource("""
            on Artifact.* where event.workItemName == "gather" {
              switch Writer to profile fast
            }
            """));
        Assert.Empty(switchDeployment.Warnings);

        var store = new InMemoryExecutionStore();
        var gateway = new ScriptedPricedGateway(0.25m, 0.25m);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, switchDeployment.Catalog), gateway);
        var switchExec = new ExecutionId("exec-ac1-wildcard");

        var switchResult = await runner.RunPlanAsync(
            Tenant, Host, switchExec, new CorrelationId("corr-wc"),
            switchDeployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping),
            "topic",
            reactions: switchDeployment.Reactions);

        Assert.True(switchResult.Completed, switchResult.Failure);
        Assert.Equal(["pinned-1", "fast-1"], gateway.Offerings.ToArray());
        Assert.Equal("fast", switchResult.State!.ProfileOf("Writer"));

        var cancelDeployment = Compile(AppSource("""
            on Artifact.Published where event.workItemName == "gather" {
              cancel
            }
            """));
        Assert.Empty(cancelDeployment.Warnings);

        var cancelStore = new InMemoryExecutionStore();
        var cancelGateway = new ScriptedPricedGateway(0.25m, 0.25m);
        var cancelRunner = new LocalWorkRunner(new AdmissionPipeline(cancelStore, cancelDeployment.Catalog), cancelGateway);
        var cancelExec = new ExecutionId("exec-ac1-cancel");

        var cancelResult = await cancelRunner.RunPlanAsync(
            Tenant, Host, cancelExec, new CorrelationId("corr-cancel"),
            cancelDeployment.PlanWith("pinned-1", reserveUsd: 0.5m),
            "topic",
            reactions: cancelDeployment.Reactions);

        Assert.False(cancelResult.Completed);
        Assert.Equal(ExecutionPhase.Cancelled, cancelResult.State!.Phase);
        Assert.Single(cancelGateway.Offerings); // compose never ran
    }

    // AC-2: an event delivered twice has one effect; idempotency key is reaction id, statement position, and event id.
    [Fact]
    public async Task DeliveringSameEventTwiceHasOneEffectAndUsesExactIdempotencyKey()
    {
        var deployment = Compile(AppSource("""
            on Budget.ThresholdReached {
              notify editor
              switch Writer to profile fast
            }
            """));

        var reaction = Assert.Single(deployment.Reactions);
        var statement = Assert.Single(reaction.Statements);
        Assert.Equal(2, statement.Position); // position 1 is 'notify editor'

        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, deployment.Catalog);
        var executionId = new ExecutionId("exec-ac2-dup");
        var corr = new CorrelationId("corr-ac2");

        var started = await pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("start"), "start:" + executionId.Value, CommandTypes.StartExecution, 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value), null, Host, Tenant, executionId, corr, null,
            new StartExecutionPayload("ReactionApp", "topic")));
        Assert.True(started.Accepted);

        // Record a model call exceeding 80% of 10 USD so RecordBudgetThreshold is accepted.
        var intent = await pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("intent"), "intent:" + executionId.Value, CommandTypes.BeginModelCall, 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value), started.State!.Revision,
            new Principal(new PrincipalId("Researcher"), CommandOrigin.Agent), Tenant, executionId, corr, null,
            new BeginModelCallPayload("gather", "pinned-1", "call:gather:" + executionId.Value, 0.5m)));
        var callDone = await pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("call-done"), "call-done:" + executionId.Value, CommandTypes.CompleteModelCall, 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value), intent.State!.Revision,
            new Principal(new PrincipalId("Researcher"), CommandOrigin.Agent), Tenant, executionId, corr, null,
            new CompleteModelCallPayload("gather", "pinned-1", "ok", 8.50m)));
        var threshold = await pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("threshold"), "threshold:" + executionId.Value, CommandTypes.RecordBudgetThreshold, 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value), callDone.State!.Revision,
            Host, Tenant, executionId, corr, null,
            new RecordBudgetThresholdPayload()));
        Assert.True(threshold.Accepted);

        var thresholdEvent = Assert.Single(
            await store.ExecutionEventsAsync(executionId),
            e => e.Type == EventTypes.BudgetThresholdReached);
        var dispatcher = new ReactionDispatcher(pipeline, "ReactionApp", deployment.Reactions);
        var expectedKey = ReactionDispatcher.IdempotencyKey(reaction.Id, 2, thresholdEvent.Id);
        Assert.Equal($"reaction:{reaction.Id}:stmt:2:event:{thresholdEvent.Id.Value}", expectedKey);

        var first = await dispatcher.DispatchEventAsync(Tenant, executionId, corr, thresholdEvent, threshold.State!);
        var second = await dispatcher.DispatchEventAsync(Tenant, executionId, corr, thresholdEvent, first.State);

        var firstCmd = Assert.Single(first.Commands);
        Assert.True(firstCmd.Outcome.Accepted);
        Assert.False(firstCmd.Outcome.Duplicate);
        Assert.Equal(expectedKey, firstCmd.IdempotencyKey);
        Assert.Equal(2, firstCmd.StatementPosition);
        Assert.Equal(thresholdEvent.Id, firstCmd.TriggeringEventId);

        var secondCmd = Assert.Single(second.Commands);
        Assert.True(secondCmd.Outcome.Accepted);
        Assert.True(secondCmd.Outcome.Duplicate);
        Assert.Equal(expectedKey, secondCmd.IdempotencyKey);

        var events = await store.ExecutionEventsAsync(executionId);
        Assert.Single(events, e => e.Type == EventTypes.AgentProfileSwitched);
    }

    // AC-3: reaction commands are issued as the application's reactor principal and pass admission; a policy can refuse them.
    [Fact]
    public async Task PolicyDeclaredInAolCanRefuseReactionSwitchAndCancelCommands()
    {
        var denySwitch = Compile(AppSource("""
            on Budget.ThresholdReached {
              switch Writer to profile fast
            }
            """, policy: "deny switch"));
        Assert.Empty(denySwitch.Warnings);

        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, denySwitch.Catalog);
        var gateway = new ScriptedPricedGateway(8.50m, 0.25m);
        var runner = new LocalWorkRunner(pipeline, gateway);
        var executionId = new ExecutionId("exec-ac3-deny-switch");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr-ac3"),
            denySwitch.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping),
            "topic",
            reactions: denySwitch.Reactions);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["pinned-1", "pinned-1"], gateway.Offerings.ToArray());
        Assert.Null(result.State!.ProfileOf("Writer"));

        var reaction = Assert.Single(denySwitch.Reactions);
        var events = await store.ExecutionEventsAsync(executionId);
        var thresholdEvent = Assert.Single(events, e => e.Type == EventTypes.BudgetThresholdReached);
        var rejected = Assert.Single(events, e => e.Type == EventTypes.CommandRejected);
        Assert.Equal(Deployment.Reactor("ReactionApp"), rejected.Actor);
        Assert.Equal(CommandOrigin.Application, rejected.Actor.Origin);
        Assert.Equal(ReactionDispatcher.IdempotencyKey(reaction.Id, 1, thresholdEvent.Id), rejected.CausationId);
        Assert.Contains(CommandTypes.SwitchAgentProfile, rejected.PayloadJson);
        Assert.Contains("\"stage\":\"Policy\"", rejected.PayloadJson);

        // Policy denying cancel also stops a cancel reaction and lets the execution finish.
        var denyCancel = Compile(AppSource("""
            on Artifact.Published where event.workItemName == "gather" {
              cancel
            }
            """, policy: "deny cancel"));
        Assert.Empty(denyCancel.Warnings);

        var cancelStore = new InMemoryExecutionStore();
        var cancelGateway = new ScriptedPricedGateway(0.25m, 0.25m);
        var cancelRunner = new LocalWorkRunner(new AdmissionPipeline(cancelStore, denyCancel.Catalog), cancelGateway);
        var cancelExec = new ExecutionId("exec-ac3-deny-cancel");

        var cancelResult = await cancelRunner.RunPlanAsync(
            Tenant, Host, cancelExec, new CorrelationId("corr-ac3-cancel"),
            denyCancel.PlanWith("pinned-1", reserveUsd: 0.5m),
            "topic",
            reactions: denyCancel.Reactions);

        Assert.True(cancelResult.Completed, cancelResult.Failure);
        Assert.Equal(ExecutionPhase.Completed, cancelResult.State!.Phase);
        Assert.Equal(2, cancelGateway.Offerings.Count);
    }

    // AC-4 (part 1): a reaction whose guard evaluates to false does nothing.
    [Fact]
    public async Task FalseGuardDoesNothing()
    {
        var deployment = Compile(AppSource("""
            on Budget.ThresholdReached where event.scope == "step" {
              switch Writer to profile fast
            }
            """));
        Assert.Empty(deployment.Warnings);
        Assert.True(Assert.Single(deployment.Reactions).Guard.IsEvaluable);

        var store = new InMemoryExecutionStore();
        var gateway = new ScriptedPricedGateway(8.50m, 0.25m);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-ac4-false");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr-ac4-false"),
            deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping),
            "topic",
            reactions: deployment.Reactions);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["pinned-1", "pinned-1"], gateway.Offerings.ToArray());
        Assert.Null(result.State!.ProfileOf("Writer"));
        var events = await store.ExecutionEventsAsync(executionId);
        Assert.Single(events, e => e.Type == EventTypes.BudgetThresholdReached);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.AgentProfileSwitched);
    }

    // AC-4 (part 2): a guard the runtime cannot evaluate is reported at deployment and never treated as true.
    [Fact]
    public async Task UnevaluableGuardIsReportedAtDeploymentAndNeverTreatedAsTrue()
    {
        var deployment = Compile(AppSource("""
            on Budget.ThresholdReached where config.allowDowngrade == true {
              switch Writer to profile fast
            }
            on Budget.ThresholdReached where execution.cost > 5 {
              switch Writer to profile fast
            }
            on Budget.ThresholdReached where unknownFn(event.scope) {
              switch Writer to profile fast
            }
            """));

        Assert.Equal(3, deployment.Reactions.Count);
        Assert.All(deployment.Reactions, r => Assert.False(r.Guard.IsEvaluable));
        Assert.Contains(deployment.Warnings, w => w.Contains("config.allowDowngrade == true") && w.Contains("guard cannot be evaluated"));
        Assert.Contains(deployment.Warnings, w => w.Contains("execution.cost > 5") && w.Contains("guard cannot be evaluated"));
        Assert.Contains(deployment.Warnings, w => w.Contains("unknownFn(event.scope)") && w.Contains("guard cannot be evaluated"));

        var store = new InMemoryExecutionStore();
        var gateway = new ScriptedPricedGateway(8.50m, 0.25m);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-ac4-uneval");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr-ac4-uneval"),
            deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping),
            "topic",
            reactions: deployment.Reactions);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["pinned-1", "pinned-1"], gateway.Offerings.ToArray());
        Assert.Null(result.State!.ProfileOf("Writer"));
        Assert.DoesNotContain(await store.ExecutionEventsAsync(executionId), e => e.Type == EventTypes.AgentProfileSwitched);
    }

    // AC-5: deployment reports only reaction commands whose part does not exist yet (such as notify), by name.
    [Fact]
    public async Task DeploymentReportsOnlyUnbuiltReactionCommandsByNameAndRunsBuiltOnes()
    {
        var deployment = Compile(AppSource("""
            on Budget.ThresholdReached {
              switch Writer to profile fast
              notify editor
              activate Produce
              assign compose to Writer
              suspend
              resume
              reoptimize
              request revision of gather
              cancel gather
            }
            on Artifact.Published where event.workItemName == "compose" {
              cancel
            }
            """));

        Assert.DoesNotContain(deployment.Warnings, w => w.Contains("reaction 'on ") && w.Contains("is not run yet"));
        Assert.DoesNotContain(deployment.Warnings, w => w.Contains("switch Writer to profile fast"));
        Assert.DoesNotContain(deployment.Warnings, w => w.Contains("'cancel'"));

        Assert.Contains(deployment.Warnings, w => w.Contains("notify editor") && w.Contains("notifications"));
        Assert.Contains(deployment.Warnings, w => w.Contains("activate Produce"));
        Assert.Contains(deployment.Warnings, w => w.Contains("assign compose to Writer"));
        Assert.Contains(deployment.Warnings, w => w.Contains("'suspend'"));
        Assert.Contains(deployment.Warnings, w => w.Contains("'resume'"));
        Assert.Contains(deployment.Warnings, w => w.Contains("'reoptimize'"));
        Assert.Contains(deployment.Warnings, w => w.Contains("request revision of gather"));
        Assert.Contains(deployment.Warnings, w => w.Contains("cancel gather"));

        // The runnable 'switch' in the mixed reaction still executes cleanly.
        var store = new InMemoryExecutionStore();
        var gateway = new ScriptedPricedGateway(8.50m, 0.25m);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-ac5-mixed");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr-ac5"),
            deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping),
            "topic",
            reactions: [deployment.Reactions[0]]);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal("fast", result.State!.ProfileOf("Writer"));
        Assert.Equal(["pinned-1", "fast-1"], gateway.Offerings.ToArray());
    }

    // Resume check: resuming an execution after a reaction already fired does not run that reaction again.
    [Fact]
    public async Task ResumingExecutionDoesNotRunReactionAgain()
    {
        var deployment = Compile(AppSource("""
            on Budget.ThresholdReached {
              switch Writer to profile fast
            }
            """));

        var store = new InMemoryExecutionStore();
        var executionId = new ExecutionId("exec-resume-once");
        var corr = new CorrelationId("corr-resume");
        var plan = deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: FastMapping);

        // First run: gather succeeds (cost 8.50 -> threshold + switch fire), compose fails transiently.
        var firstGateway = new FailOnCallGateway(failCallNumber: 2, costs: [8.50m, 0.25m]);
        var firstRunner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), firstGateway);
        var firstRun = await firstRunner.RunPlanAsync(
            Tenant, Host, executionId, corr, plan, "topic", reactions: deployment.Reactions);

        Assert.False(firstRun.Completed);
        var midState = await store.FindExecutionAsync(executionId);
        Assert.Equal(ExecutionPhase.Running, midState!.Phase);
        Assert.Equal("fast", midState.ProfileOf("Writer"));
        var midEvents = await store.ExecutionEventsAsync(executionId);
        Assert.Single(midEvents, e => e.Type == EventTypes.BudgetThresholdReached);
        Assert.Single(midEvents, e => e.Type == EventTypes.AgentProfileSwitched);

        // Second run: fresh runner and fresh dispatcher replay the event log from sequence 0.
        var secondGateway = new ScriptedPricedGateway(0.25m);
        var secondRunner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), secondGateway);
        var resumed = await secondRunner.RunPlanAsync(
            Tenant, Host, executionId, corr, plan, "topic", reactions: deployment.Reactions);

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(ExecutionPhase.Completed, resumed.State!.Phase);
        Assert.Equal(["fast-1"], secondGateway.Offerings.ToArray());

        var finalEvents = await store.ExecutionEventsAsync(executionId);
        Assert.Single(finalEvents, e => e.Type == EventTypes.BudgetThresholdReached);
        Assert.Single(finalEvents, e => e.Type == EventTypes.AgentProfileSwitched);
    }

    // Cycle bound: chained reactions stop at the configured command budget instead of looping forever.
    [Fact]
    public async Task ChainedReactionsStopAtCommandBudget()
    {
        var deployment = Compile(AppSource("""
            on Execution.Started {
              switch Writer to profile fast
            }
            on Agent.ProfileSwitched where event.profile == "fast" {
              switch Writer to profile thorough
            }
            on Agent.ProfileSwitched where event.profile == "thorough" {
              switch Writer to profile fast
            }
            """, extraProfiles: """
            profile thorough {
              model { require tier >= advanced }
            }
            """));
        Assert.Empty(deployment.Warnings);

        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, deployment.Catalog);
        var executionId = new ExecutionId("exec-cycle-cap");
        var corr = new CorrelationId("corr-cycle");

        var started = await pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("start"), "start:" + executionId.Value, CommandTypes.StartExecution, 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value), null, Host, Tenant, executionId, corr, null,
            new StartExecutionPayload("ReactionApp", "topic")));
        Assert.True(started.Accepted);

        var dispatcher = new ReactionDispatcher(pipeline, "ReactionApp", deployment.Reactions, maxCommandsPerDispatch: 5);
        var dispatched = await dispatcher.DispatchAsync(Tenant, executionId, corr, started.State!);

        Assert.True(dispatched.BudgetReached);
        Assert.Equal(5, dispatched.Commands.Count);
        Assert.Equal(5, (await store.ExecutionEventsAsync(executionId)).Count(e => e.Type == EventTypes.AgentProfileSwitched));
    }

    private sealed class ScriptedPricedGateway(params decimal[] costs) : IInferenceGateway
    {
        private int _index;
        public List<string> Offerings { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Offerings.Add(request.OfferingId);
            var idx = Math.Min(_index++, costs.Length - 1);
            return Task.FromResult(new InferenceResponse(
                request.OfferingId,
                $$"""{"body":"response-{{_index}}"}""",
                costs[idx]));
        }
    }

    private sealed class FailOnCallGateway(int failCallNumber, decimal[] costs) : IInferenceGateway
    {
        private int _calls;
        public List<string> Offerings { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            var current = ++_calls;
            Offerings.Add(request.OfferingId);
            if (current == failCallNumber)
            {
                throw new InferenceException("transient gateway outage");
            }

            var idx = Math.Min(current - 1, costs.Length - 1);
            return Task.FromResult(new InferenceResponse(
                request.OfferingId,
                $$"""{"body":"response-{{current}}"}""",
                costs[idx]));
        }
    }
}
