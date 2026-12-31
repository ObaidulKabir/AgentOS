using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using AgentOS.Resources;
using AgentOS.Runtime.Services;
using AgentOS.Tests;

namespace AgentOS.Runtime.Services.Tests;

public class LocalWorkRunnerTests
{
    private const string Source = """
        module demo.summarize

        capability Summarize(text: Text) -> Text {
          effects none
        }

        agent Summarizer {
          role "You summarize the input."
          provides Summarize
        }

        application SummarizeOnce {
          input text: Text

          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
            outcome summary = summarize.output
          }
        }
        """;

    [Fact]
    public async Task ADeclaredWorkItemRunsOnceAndPublishesTheRecordedResponse()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string>
        {
            ["pinned-1"] = "a short summary",
        });
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-summarize");
        var step = Step(declared, "hello world", "pinned-1");

        var first = await runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step);
        var second = await runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.True(first.Completed, first.Failure);
        Assert.Equal("a short summary", Assert.Single(first.Publish!.State!.Artifacts).Content);
        Assert.Equal("pinned-1", first.Inference!.OfferingId);
        Assert.Equal("hello world", gateway.LastRequest!.InputText);
        Assert.Equal(declared.Instruction, gateway.LastRequest.Instruction);
        Assert.True(second.Completed, second.Failure);
        Assert.Null(second.Publish);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal(
            new[]
            {
                EventTypes.ExecutionStarted,
                EventTypes.StepStarted,
                EventTypes.ModelCallIntentRecorded,
                EventTypes.ModelCallCompleted,
                EventTypes.ArtifactPublished,
                EventTypes.StepCompleted,
            },
            (await store.ExecutionEventsAsync(executionId)).Select(e => e.Type).ToArray());
        Assert.Equal("completed", (await store.FindExecutionAsync(executionId))!.Steps.Single().Outcome);
    }

    [Fact]
    public async Task ACrashAfterTheCallReusesTheGatewayResult()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        gateway.AfterRecord = _ => throw new InferenceException("killed after the call");
        var (runner, store, pipeline) = Runner(gateway);
        var executionId = new ExecutionId("exec-crash-call");
        var step = Step(declared, "hello", "pinned-1");

        var killed = await runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step);
        gateway.AfterRecord = null;
        var resumed = await new LocalWorkRunner(pipeline, gateway).RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.False(killed.Completed);
        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal("a short summary", Assert.Single((await store.FindExecutionAsync(executionId))!.Artifacts).Content);
    }

    [Fact]
    public async Task ACrashAfterTheJournaledResponseDoesNotCallAgain()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        var (runner, store, pipeline) = Runner(gateway);
        runner.BeforePublish = () => throw new InvalidOperationException("killed before publish");
        var executionId = new ExecutionId("exec-crash-journal");
        var step = Step(declared, "hello", "pinned-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step));
        var resumed = await new LocalWorkRunner(pipeline, gateway).RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal("a short summary", Assert.Single((await store.FindExecutionAsync(executionId))!.Artifacts).Content);
        Assert.Equal("a short summary", (await store.FindExecutionAsync(executionId))!.ModelCalls.Single().Content);
    }

    [Fact]
    public async Task AnUnpinnedOfferingDoesNotPublish()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string>
        {
            ["pinned-1"] = "a short summary",
        });
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-miss");

        var result = await runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Step(declared, "hello", "other-model"));

        Assert.False(result.Completed);
        Assert.Null(result.Publish);
        Assert.Empty((await store.FindExecutionAsync(executionId))!.Artifacts);
        Assert.Equal(0, gateway.CallCount);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.StepStarted, EventTypes.ModelCallIntentRecorded, EventTypes.ModelCallFailed },
            (await store.ExecutionEventsAsync(executionId)).Select(e => e.Type).ToArray());
        Assert.Null((await store.FindExecutionAsync(executionId))!.Steps.Single().Outcome);
        Assert.Equal(1, (await store.FindExecutionAsync(executionId))!.ModelCalls.Single().FailedAttempts);
    }

    [Fact]
    public async Task AModelCallThatKeepsFailingFailsTheExecutionOnceItsAttemptsAreUsedUp()
    {
        var gateway = new FlakyGateway(failures: int.MaxValue);
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-flaky");

        for (var run = 1; run <= 2; run++)
        {
            var result = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(Plan(Source)), "x");

            Assert.False(result.Completed);
            Assert.False(result.ModelCallGaveUp);
            var state = (await store.FindExecutionAsync(executionId))!;
            Assert.Equal(ExecutionPhase.Running, state.Phase);
            Assert.Equal(run, state.ModelCalls.Single().FailedAttempts);
            Assert.Equal("provider is down", state.ModelCalls.Single().LastFailure);
        }

        var last = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(Plan(Source)), "x");

        Assert.True(last.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Failed, last.State!.Phase);
        Assert.Equal(3, gateway.Calls);
        var failed = (await store.ExecutionEventsAsync(executionId))[^1];
        Assert.Equal(EventTypes.ExecutionFailed, failed.Type);
        var reason = System.Text.Json.JsonDocument.Parse(failed.PayloadJson).RootElement.GetProperty("reason").GetString();
        Assert.Equal("The model call for 'summarize' failed 3 times on offering 'pinned-1'; the last failure: provider is down", reason);

        var after = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(Plan(Source)), "x");
        Assert.False(after.Completed);
        Assert.Equal(3, gateway.Calls);
    }

    [Fact]
    public async Task ACallThatFailsThenAnswersCompletesAndKeepsItsCount()
    {
        var gateway = new FlakyGateway(failures: 1);
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-recovers");

        var first = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(Plan(Source)), "x");
        var second = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(Plan(Source)), "x");

        Assert.False(first.Completed);
        Assert.True(second.Completed, second.Failure);
        var state = (await store.FindExecutionAsync(executionId))!;
        Assert.Equal(ExecutionPhase.Completed, state.Phase);
        Assert.Equal(1, state.ModelCalls.Single().FailedAttempts);
        Assert.Equal("out:summarize", state.ModelCalls.Single().Content);
    }

    [Fact]
    public async Task AResumeAfterTheLastAttemptDoesNotCallTheModelAgain()
    {
        // Single-step runs record failures but do not fail the execution, as a crash between the
        // last recorded attempt and FailExecution would leave it.
        var gateway = new FlakyGateway(failures: int.MaxValue);
        var (runner, store, _) = Runner(gateway, maxFailedAttempts: 2);
        var executionId = new ExecutionId("exec-crashed");
        await runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Step(Compile(), "x", "pinned-1"));
        var gaveUp = await runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Step(Compile(), "x", "pinned-1"));
        Assert.True(gaveUp.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Running, (await store.FindExecutionAsync(executionId))!.Phase);

        var resumed = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(Plan(Source)), "x");

        Assert.True(resumed.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Failed, resumed.State!.Phase);
        Assert.Equal(2, gateway.Calls);
    }

    [Fact]
    public async Task ACrashAfterPublishCompletesTheSameStep()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        var (runner, store, pipeline) = Runner(gateway);
        runner.BeforeStepComplete = () => throw new InvalidOperationException("killed before the step completed");
        var executionId = new ExecutionId("exec-crash-step");
        var step = Step(declared, "hello", "pinned-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step));
        var open = await store.FindExecutionAsync(executionId);
        Assert.NotNull(open);
        Assert.Single(open.Artifacts);
        Assert.Null(Assert.Single(open.Steps).Outcome);

        var resumed = await new LocalWorkRunner(pipeline, gateway).RunAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Null(resumed.Publish);
        Assert.Equal(1, gateway.CallCount);
        var closed = await store.FindExecutionAsync(executionId);
        Assert.NotNull(closed);
        Assert.Single(closed.Artifacts);
        Assert.Equal("completed", Assert.Single(closed.Steps).Outcome);
        Assert.Equal(6, (await store.ExecutionEventsAsync(executionId)).Count);
    }

    [Fact]
    public async Task ALaterWorkItemReceivesTheEarlierArtifact()
    {
        const string source = """
            module demo.brief

            capability GatherFindings(topic: Text) -> Text { effects none }
            capability ComposeBrief(findings: Text) -> Text { effects none }

            agent Researcher {
              role "You gather findings."
              provides GatherFindings
            }

            agent Writer {
              role "You write the brief."
              provides ComposeBrief
            }

            application MarketOnce {
              input topic: Text
              objective Produce achievement {
                work compose = ComposeBrief(gather.output) by Writer
                work gather = GatherFindings(topic) by Researcher
              }
            }
            """;
        var plan = Plan(source);
        Assert.Equal(["gather", "compose"], plan.Select(item => item.WorkItemName).ToArray());

        var gateway = new RecordingGateway();
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-two");
        var result = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "a topic");

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["gather", "compose"], gateway.Requests.Select(r => r.WorkItemName).ToArray());
        Assert.Equal("a topic", gateway.Requests[0].InputText);
        Assert.Equal("You gather findings.", gateway.Requests[0].Instruction);
        Assert.Equal("out:gather [c1].", gateway.Requests[1].InputText);
        Assert.Equal("You write the brief.", gateway.Requests[1].Instruction);
        Assert.Equal("out:gather [c1].", (await store.FindExecutionAsync(executionId))!.Artifacts.Single(a => a.WorkItemName == "gather").Content);
        Assert.Equal("out:compose [c1].", (await store.FindExecutionAsync(executionId))!.Artifacts.Single(a => a.WorkItemName == "compose").Content);
        var events = await store.ExecutionEventsAsync(executionId);
        Assert.Equal(12, events.Count);
        Assert.Equal(EventTypes.ExecutionCompleted, events[^1].Type);
        Assert.Equal(ExecutionPhase.Completed, result.State!.Phase);
    }

    [Fact]
    public async Task MarketBriefRunsItsWholeGateAndRecordsEachResult()
    {
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var compiled = Deployment.Compile(File.ReadAllText(MarketBriefPath()), new TenantId("local"), host, callers: [], MarketBriefQuality.Setup);
        Assert.Null(compiled.Error);
        var deployment = compiled.Deployment!;
        Assert.Equal(["gather", "compose"], deployment.Plan.Select(item => item.WorkItemName).ToArray());
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("not enforced yet", StringComparison.Ordinal));
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("money <= 10 USD", StringComparison.Ordinal));
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("wallTime", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromMinutes(30), deployment.WallTime);
        // Two work items and the gate's one model evaluation share the 10 USD limit.
        Assert.Equal(3.33m, deployment.PlanWith("pinned-1")[0].ReserveUsd);
        Assert.Equal(2m, deployment.PlanWith("pinned-1")[0].AgentReserveUsd);
        Assert.Equal(3m, deployment.PlanWith("pinned-1")[1].AgentReserveUsd);

        var gateway = new RecordingGateway();
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-market-brief");
        var result = await runner.RunPlanAsync(
            deployment.Tenant,
            deployment.Host,
            executionId,
            new CorrelationId("corr"),
            deployment.PlanWith("pinned-1"),
            "EU payments");

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(ExecutionPhase.Completed, result.State!.Phase);
        Assert.Equal(new decimal?[] { 2m, 3m, 3.33m }, result.State.ModelCalls.Select(call => call.ReservedUsd));
        Assert.Equal(["gather", "compose"], gateway.Requests.Select(request => request.WorkItemName).ToArray());
        Assert.Equal("EU payments", gateway.Requests[0].InputText);
        Assert.Contains("You research a market topic", gateway.Requests[0].Instruction);
        Assert.Equal(TypedAnswers.Findings("out:gather [c1]."), gateway.Requests[1].InputText);
        Assert.Contains("You write a concise market brief", gateway.Requests[1].Instruction);
        Assert.Equal(
            [
                EventTypes.ExecutionStarted,
                EventTypes.StepStarted,
                EventTypes.ModelCallIntentRecorded,
                EventTypes.ModelCallCompleted,
                // The answer fits its declared type.
                EventTypes.QualityVerdictRecorded,
                EventTypes.ArtifactPublished,
                EventTypes.StepCompleted,
                EventTypes.StepStarted,
                EventTypes.ModelCallIntentRecorded,
                EventTypes.ModelCallCompleted,
                EventTypes.QualityVerdictRecorded,
                // The gate: the built-in criterion, the judge's journaled call and its result, the advisory criterion, the verdict.
                EventTypes.QualityVerdictRecorded,
                EventTypes.ModelCallIntentRecorded,
                EventTypes.ModelCallCompleted,
                EventTypes.QualityVerdictRecorded,
                EventTypes.QualityVerdictRecorded,
                EventTypes.GateDecided,
                EventTypes.ArtifactPublished,
                EventTypes.StepCompleted,
                EventTypes.ExecutionCompleted,
            ],
            (await store.ExecutionEventsAsync(executionId)).Select(happened => happened.Type).ToArray());
        // Only the gated compose step is judged, and every criterion of its draft passed.
        Assert.True(result.State.VerdictOf("compose", 1, "CitationCoverage")!.Passed);
        Assert.True(result.State.VerdictOf("compose", 1, "Consistency")!.Passed);
        Assert.True(result.State.GateVerdictOf("compose", 1)!.Passed);
        Assert.Null(result.State.GateVerdictOf("gather", 1));
    }

    [Theory]
    [InlineData("4.50", true)]
    [InlineData("1.00", false)]
    public async Task CrossingTheWarningShareSwitchesTheProfileBeforeTheNextCall(string firstCallCost, bool crossed)
    {
        var deployment = CompileMarketBrief();
        var cost = decimal.Parse(firstCallCost, System.Globalization.CultureInfo.InvariantCulture);
        // Gather costs firstCallCost; with compose's 5 USD reservation still to come, only 4.50 is under 80% of 10.
        var gateway = new PricedGateway(cost == 4.50m ? 8.50m : cost);
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-threshold");
        var plan = deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: new Dictionary<(string, string), string> { [("Writer", "fast")] = "fast-1" });

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, executionId, new CorrelationId("corr"), plan, "EU payments",
            thresholdSwitches: deployment.ThresholdSwitches);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["pinned-1", crossed ? "fast-1" : "pinned-1"], gateway.Offerings.ToArray());
        Assert.Equal(crossed, result.State!.BudgetThresholdReached);
        Assert.Equal(crossed ? "fast" : null, result.State.ProfileOf("Writer"));
        var events = (await store.ExecutionEventsAsync(executionId)).Select(e => e.Type).ToList();
        Assert.Equal(crossed ? 1 : 0, events.Count(type => type == EventTypes.BudgetThresholdReached));
        Assert.Equal(crossed ? 1 : 0, events.Count(type => type == EventTypes.AgentProfileSwitched));
    }

    [Fact]
    public async Task APolicyThatDeniesTheSwitchLeavesTheWorkOnItsOffering()
    {
        var deployment = CompileMarketBrief();
        var catalog = new AdmissionCatalog(
            [deployment.Host.Id, new PrincipalId("Researcher"), new PrincipalId("Writer"), Deployment.Reactor("MarketBrief").Id, Deployment.QualityEngine.Id],
            [
                new Grant(deployment.Tenant, Deployment.QualityEngine.Id, AdmissionActions.QualityVerdict),
                new Grant(deployment.Tenant, Deployment.QualityEngine.Id, AdmissionActions.ModelCall),
                .. new[] { AdmissionActions.StartExecution, AdmissionActions.RecordStep, AdmissionActions.CompleteExecution, AdmissionActions.RecordBudget }
                    .Select(action => new Grant(deployment.Tenant, deployment.Host.Id, action)),
                .. new[] { "Researcher", "Writer" }.SelectMany(agent => new[] { AdmissionActions.ModelCall, AdmissionActions.PublishArtifact }
                    .Select(action => new Grant(deployment.Tenant, new PrincipalId(agent), action))),
                new Grant(deployment.Tenant, Deployment.Reactor("MarketBrief").Id, AdmissionActions.SwitchProfile),
            ],
            [.. new[] { "Researcher", "Writer" }.SelectMany(agent => new[] { AdmissionActions.ModelCall, AdmissionActions.PublishArtifact }
                .Select(action => new AutonomyConstraint(new PrincipalId(agent), action, AutonomyVerdict.Allow)))],
            [new PolicyConstraint(AdmissionActions.SwitchProfile, AutonomyVerdict.Deny)],
            money: [new MoneyBudgetRule(10m)],
            warnAt: 0.8m,
            profiles: [new DeclaredProfile("Writer", "fast")]);
        var gateway = new PricedGateway(8.50m);
        var runner = new LocalWorkRunner(new AdmissionPipeline(new InMemoryExecutionStore(), catalog), gateway);
        var plan = deployment.PlanWith("pinned-1", reserveUsd: 0.5m, profileOfferings: new Dictionary<(string, string), string> { [("Writer", "fast")] = "fast-1" });

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("exec-deny-switch"), new CorrelationId("corr"), plan, "x",
            thresholdSwitches: deployment.ThresholdSwitches);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["pinned-1", "pinned-1"], gateway.Offerings.ToArray());
        Assert.Null(result.State!.ProfileOf("Writer"));
    }

    private static readonly OfferingCatalog Catalog = new("test-1",
    [
        Offering("small", "acme", "standard", 250_000, 1m),
        Offering("judge-same-developer", "acme", "advanced", 250_000, 20m),
        Offering("big", "other", "advanced", 1_000_000, 5m),
        Offering("short", "third", "premium", 32_000, 0.1m),
    ]);

    private static ModelOffering Offering(string id, string family, string tier, long window, decimal price) =>
        new(id, family, "P", tier, window, ["toolUse"], price, price);

    private static Task<LocalRunResult> RunSelected(
        Deployment deployment, IExecutionStore store, IInferenceGateway gateway, OfferingCatalog catalog, string execution) =>
        new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway).RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId(execution), new CorrelationId("corr"), deployment.PlanWith("", reserveUsd: 0.5m), "EU payments",
            thresholdSwitches: deployment.ThresholdSwitches, selection: new ModelSelection(catalog, deployment.Models!));

    [Fact]
    public async Task EachWorkItemGetsTheCheapestFeasibleOfferingAndTheChoiceIsRecorded()
    {
        var deployment = CompileMarketBrief();
        var gateway = new PricedGateway(0.10m);
        var store = new InMemoryExecutionStore();

        var result = await RunSelected(deployment, store, gateway, Catalog, "exec-selected");

        Assert.True(result.Completed, result.Failure);
        // Gather: "short" has too little context. Compose: its gate needs an advanced judge from another developer.
        Assert.Equal(["small", "small"], gateway.Offerings.ToArray());
        Assert.Equal("small", result.State!.AllocationOf("compose")!.OfferingId);
        var made = (await store.ExecutionEventsAsync(new ExecutionId("exec-selected"))).Where(e => e.Type == EventTypes.AllocationMade).ToList();
        Assert.Equal(2, made.Count);
        Assert.Contains("does not meet", made[0].PayloadJson);
        Assert.Contains("evaluatorPlan", made[1].PayloadJson);
        Assert.Contains("test-1", made[1].PayloadJson);
    }

    [Fact]
    public async Task AGateWithNoIndependentEvaluatorMakesTheAllocationInfeasible()
    {
        var deployment = CompileMarketBrief();
        var onlyOneDeveloper = Catalog with { Offerings = Catalog.Offerings.Where(o => o.ModelFamily == "acme").ToList() };
        var gateway = new PricedGateway(0.10m);
        var store = new InMemoryExecutionStore();

        var result = await RunSelected(deployment, store, gateway, onlyOneDeveloper, "exec-infeasible");

        Assert.False(result.Completed);
        Assert.Contains("No offering is feasible for work item 'compose'", result.Failure);
        Assert.Contains("independent (by modelFamily)", result.Failure);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        Assert.Single(gateway.Offerings);
        var types = (await store.ExecutionEventsAsync(new ExecutionId("exec-infeasible"))).Select(e => e.Type).ToList();
        Assert.Contains(EventTypes.AllocationInfeasible, types);
        Assert.Equal(EventTypes.ExecutionFailed, types[^1]);
    }

    [Fact]
    public async Task AResumedRunKeepsTheAllocatedOfferingWhenTheCatalogChanges()
    {
        var deployment = CompileMarketBrief();
        var store = new InMemoryExecutionStore();
        var first = await RunSelected(deployment, store, new FailingGateway("compose"), Catalog, "exec-resume-selected");
        Assert.False(first.Completed);

        var cheaper = Catalog with { Version = "test-2", Offerings = [.. Catalog.Offerings, Offering("cheaper", "new", "standard", 250_000, 0.01m)] };
        var gateway = new PricedGateway(0.10m);
        var second = await RunSelected(deployment, store, gateway, cheaper, "exec-resume-selected");

        Assert.True(second.Completed, second.Failure);
        Assert.Equal(["small"], gateway.Offerings.ToArray());
    }

    [Fact]
    public async Task AProfileSwitchReallocatesByTheProfilesRequirements()
    {
        var deployment = CompileMarketBrief();
        var gateway = new PricedGateway(8.50m);
        var catalog = Catalog with { Offerings = [.. Catalog.Offerings, Offering("basic", "new", "basic", 250_000, 0.01m)] };

        var result = await RunSelected(deployment, new InMemoryExecutionStore(), gateway, catalog, "exec-profile-selected");

        Assert.True(result.Completed, result.Failure);
        // Writer's default has no tier requirement; "fast" asks for standard or better.
        Assert.Equal(["basic", "small"], gateway.Offerings.ToArray());
        Assert.Equal("fast", result.State!.AllocationOf("compose")!.Profile);
    }

    [Fact]
    public void ATokenLimitIsEnforcedAndDoesNotWarn()
    {
        var deployment = App("""
            module demo.tokens
            capability Note(deadline: Duration) -> Text { effects none }
            agent Writer {
              role "You write."
              provides Note
              autonomy { allow call
                allow publish }
            }
            application Brief {
              input deadline: Duration = 30 min
              budget {
                tokens <= 1000
                wallTime <= deadline
              }
              objective Goal achievement {
                work note = Note(deadline) by Writer
              }
            }
            """);

        Assert.True(deployment.Catalog.HasTokenLimit);
        Assert.Equal(1000, deployment.Catalog.SmallestTokenHardLimit);
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("tokens", StringComparison.Ordinal));
        // A time limit beside it is enforced too (ADR-0050).
        Assert.Equal(TimeSpan.FromMinutes(30), deployment.WallTime);
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("wallTime", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CrossingTheTokenWarningShareRecordsTheThreshold()
    {
        var deployment = App("""
            module demo.tokens
            capability Gather(text: Text) -> Text { effects none }
            capability Compose(findings: Text) -> Text { effects none }
            agent Writer {
              role "Write."
              provides Gather
              provides Compose
              profile fast { model { require tier >= basic } }
              autonomy { allow call
                allow publish }
            }
            application Brief {
              input text: Text
              budget { tokens <= 1000 warn at 80% }
              objective Goal achievement {
                work gather = Gather(text) by Writer
                work compose = Compose(gather.output) by Writer
              }
              on Budget.ThresholdReached where event.scope == execution {
                switch Writer to profile fast
              }
            }
            """);
        var offerings = OfferingCatalog.Parse("""
            { "version": "t", "offerings": {
              "pinned-1": { "modelFamily": "f", "tier": "basic", "contextWindow": 8000, "maxOutputTokens": 4 },
              "fast-1": { "modelFamily": "f", "tier": "basic", "contextWindow": 8000, "maxOutputTokens": 4 }
            } }
            """);
        var gateway = new TokenGateway(used: 900);
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-token-threshold");
        var plan = deployment.PlanWith(
            "pinned-1",
            reserveUsd: null,
            profileOfferings: new Dictionary<(string, string), string> { [("Writer", "fast")] = "fast-1" },
            offerings: offerings);

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, executionId, new CorrelationId("corr"), plan, "x",
            thresholdSwitches: deployment.ThresholdSwitches);

        Assert.True(result.Completed, result.Failure);
        Assert.True(result.State!.BudgetThresholdReached);
        Assert.Equal("fast", result.State.ProfileOf("Writer"));
        Assert.Equal(["pinned-1", "fast-1"], gateway.Offerings.ToArray());
        var events = await store.ExecutionEventsAsync(executionId);
        Assert.Contains(events, happened => happened.Type == EventTypes.BudgetThresholdReached);
        Assert.All(result.State.ModelCalls.Where(call => call.Content is not null), call => Assert.Equal(900, call.ActualTokens));
    }

    private sealed class TokenGateway(int used) : IInferenceGateway
    {
        private readonly List<string> _offerings = [];

        public IReadOnlyList<string> Offerings => _offerings;

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            _offerings.Add(request.OfferingId);
            return Task.FromResult(new InferenceResponse(request.OfferingId, "out:" + request.WorkItemName, InputTokens: used, OutputTokens: 0));
        }
    }

    private static Deployment CompileMarketBrief()
    {
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var compiled = Deployment.Compile(File.ReadAllText(MarketBriefPath()), new TenantId("local"), host, callers: [], MarketBriefQuality.Setup);
        Assert.Null(compiled.Error);
        return compiled.Deployment!;
    }

    private sealed class PricedGateway(decimal firstCost) : IInferenceGateway
    {
        private readonly List<string> _offerings = [];

        public IReadOnlyList<string> Offerings => _offerings;

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            if (MarketBriefQuality.IsJudgeCall(request.WorkItemName))
            {
                return Task.FromResult(new InferenceResponse(request.OfferingId, MarketBriefQuality.JudgeAnswer, 0m));
            }

            var cost = _offerings.Count == 0 ? firstCost : 0.10m;
            _offerings.Add(request.OfferingId);
            return Task.FromResult(new InferenceResponse(request.OfferingId, TypedAnswers.For(request, "out:" + request.WorkItemName + (request.WorkItemName is "gather" or "compose" ? " [c1]." : "")), cost));
        }
    }

    [Fact]
    public async Task DenyingANamedCapabilityDoesNotDenyModelCalls()
    {
        var deployment = Summarizer("allow call", "allow publish", "deny call WebSearch");
        var gateway = new RecordingGateway();
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("exec-capability-deny"), new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "x");

        Assert.True(result.Completed, result.Failure);
        Assert.Single(gateway.Requests);
        Assert.Equal(AutonomyDecision.Deny, deployment.Catalog.AutonomyFor(new PrincipalId("Summarizer"), AdmissionActions.InvokeTool("WebSearch")));
    }

    [Fact]
    public async Task ABareDenyCallStillDeniesModelCalls()
    {
        var deployment = Summarizer("allow call", "allow publish", "deny call");
        var gateway = new RecordingGateway();
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("exec-call-deny"), new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "x");

        Assert.False(result.Completed);
        Assert.Empty(gateway.Requests);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        Assert.Equal(AutonomyDecision.Deny, deployment.Catalog.AutonomyFor(new PrincipalId("Summarizer"), AdmissionActions.ModelCall));
    }

    [Fact]
    public void RulesThatAdmissionCannotEnforceAreReportedNotInstalled()
    {
        var deployment = Summarizer(
            ["allow call", "allow publish", "allow tools with effects read.*", "deny delegate", "deny message", "allow split depth <= 1",
                "allow spend <= 2 USD per assignment", "deny teleport"],
            policy: "deny allocate");

        Assert.Equal(
            [
                "autonomy rule 'allow tools with effects read . *' of agent 'Summarizer' is not enforced yet: the kernel does not check effect classes yet, so a rule with an effect filter is not installed",
                "autonomy rule 'deny message' of agent 'Summarizer' is not enforced yet: no admitted command is checked as 'coordination.message'",
                "autonomy rule 'deny teleport' of agent 'Summarizer' names no known action and is ignored",
            ],
            deployment.Warnings);
        var agent = new PrincipalId("Summarizer");
        Assert.Equal(AutonomyDecision.Allow, deployment.Catalog.AutonomyFor(agent, AdmissionActions.ModelCall));
        Assert.Equal(AutonomyDecision.Allow, deployment.Catalog.AutonomyFor(agent, AdmissionActions.PublishArtifact));
        // A split with a depth is enforced now, with its depth as the limit (ADR-0043).
        Assert.Equal(1, deployment.Catalog.SplitDepthFor(agent));
        Assert.Equal(2m, deployment.Catalog.AssignmentSpendHardLimit(agent));
    }

    [Theory]
    [InlineData("allow spend <= 2 EUR per assignment")]
    [InlineData("allow spend <= 2 USD")]
    [InlineData("allow spend <= 2 USD per assignment where input == \"one\"")]
    public async Task AnUnreadableSpendRuleStopsTheCallBeforeTheGateway(string rule)
    {
        var deployment = Summarizer("allow call", "allow publish", rule);
        Assert.Contains(deployment.Warnings, warning => warning.Contains("unreadable assignment spend limit", StringComparison.Ordinal));
        var gateway = new RecordingGateway();
        var runner = new LocalWorkRunner(new AdmissionPipeline(new InMemoryExecutionStore(), deployment.Catalog), gateway);

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("unreadable-spend"), new CorrelationId("corr"),
            deployment.PlanWith("pinned-1", reserveUsd: 0.1m), "one");

        Assert.Equal(AdmissionStage.Budget, result.Rejection?.DecidingStage);
        Assert.Equal("assignment-spend-unevaluable", result.Rejection?.Rule);
        Assert.Empty(gateway.Requests);
    }

    [Fact]
    public async Task AnExplicitReservationAboveTheAssignmentLimitIsNotReduced()
    {
        var deployment = Summarizer("allow call", "allow publish", "allow spend <= 0.50 USD per assignment");
        var gateway = new RecordingGateway();
        var runner = new LocalWorkRunner(new AdmissionPipeline(new InMemoryExecutionStore(), deployment.Catalog), gateway);
        Assert.Equal(0.50m, Assert.Single(deployment.PlanWith("pinned-1")).AgentReserveUsd);

        var result = await runner.RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("explicit-spend"), new CorrelationId("corr"),
            deployment.PlanWith("pinned-1", reserveUsd: 0.51m), "one");

        Assert.Equal(AdmissionStage.Budget, result.Rejection?.DecidingStage);
        Assert.Equal("assignment-spend-exhausted", result.Rejection?.Rule);
        Assert.Empty(gateway.Requests);
    }

    [Fact]
    public void ADelegationAllowWithoutADepthIsNotInstalledAndIsReported()
    {
        var deployment = Summarizer("allow call", "allow publish", "allow delegate");

        Assert.Contains("autonomy rule 'allow delegate' of agent 'Summarizer' is not installed: a delegation needs a depth, written 'allow delegate depth <= N'", deployment.Warnings);
        Assert.Equal(0, deployment.Catalog.DelegateDepthFor(new PrincipalId("Summarizer")));
    }

    [Fact]
    public void ADelegationDepthIsInstalledAsTheAgentsLimit()
    {
        var deployment = Summarizer("allow call", "allow publish", "allow delegate depth <= 2");

        Assert.Equal(2, deployment.Catalog.DelegateDepthFor(new PrincipalId("Summarizer")));
    }

    [Fact]
    public void ADenyDelegateIsEnforcedAndNotReported()
    {
        var deployment = Summarizer("allow call", "allow publish", "deny delegate");

        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("delegate", StringComparison.Ordinal));
        Assert.Equal(AutonomyDecision.Deny, deployment.Catalog.AutonomyFor(new PrincipalId("Summarizer"), AdmissionActions.Delegate));
    }

    [Theory]
    [InlineData("call", AdmissionActions.ModelCall, VerbEnforcement.Admission)]
    [InlineData("call WebSearch", "capability.invoke:WebSearch", VerbEnforcement.Admission)]
    [InlineData("call WebSearch Email", AutonomyActions.CapabilityInvoke, VerbEnforcement.NotYet)]
    [InlineData("tools with effects read.*", AutonomyActions.CapabilityInvoke, VerbEnforcement.NotYet)]
    [InlineData("tools", AutonomyActions.CapabilityInvoke, VerbEnforcement.Admission)]
    [InlineData("publish", AdmissionActions.PublishArtifact, VerbEnforcement.Admission)]
    [InlineData("step", AdmissionActions.RecordStep, VerbEnforcement.Admission)]
    [InlineData("start", AdmissionActions.StartExecution, VerbEnforcement.Admission)]
    [InlineData("cancel", AdmissionActions.CancelExecution, VerbEnforcement.Admission)]
    [InlineData("complete", AdmissionActions.CompleteExecution, VerbEnforcement.Admission)]
    [InlineData("fail", AdmissionActions.FailExecution, VerbEnforcement.Admission)]
    [InlineData("delegate", "coordination.delegate", VerbEnforcement.Admission)]
    [InlineData("delegate depth <= 1", "coordination.delegate", VerbEnforcement.Admission)]
    [InlineData("delegate depth < 1", "coordination.delegate", VerbEnforcement.NotYet)]
    [InlineData("message Researcher", "coordination.message:Researcher", VerbEnforcement.Admission)]
    [InlineData("split depth <= 1", AdmissionActions.WorkSplit, VerbEnforcement.Admission)]
    [InlineData("split", AdmissionActions.WorkSplit, VerbEnforcement.Admission)]
    [InlineData("split depth < 1", AdmissionActions.WorkSplit, VerbEnforcement.NotYet)]
    [InlineData("allocate", "resource.allocate", VerbEnforcement.Admission)]
    [InlineData("spend <= 2 USD per assignment", null, VerbEnforcement.Budget)]
    [InlineData("teleport", null, VerbEnforcement.Unknown)]
    public void EachAolVerbHasOneAdmissionKey(string action, string? key, VerbEnforcement enforcement)
    {
        var resolved = AutonomyActions.Resolve(action);

        Assert.Equal(key, resolved.Key);
        Assert.Equal(enforcement, resolved.Enforcement);
    }

    private static Deployment App(string source)
    {
        var compiled = Deployment.Compile(source, Tenant, Issuer, callers: []);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private static Deployment Summarizer(params string[] autonomy) => Summarizer(autonomy, policy: null);

    private static Deployment Summarizer(string[] autonomy, string? policy)
    {
        var policyBlock = policy is null ? "" : $"policy Keep {{\n    {policy}\n  }}";
        var source = $$"""
            module demo.summarize

            capability Summarize(text: Text) -> Text { effects none }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                {{string.Join("\n    ", autonomy)}}
              }
            }

            application SummarizeOnce {
              input text: Text
              {{policyBlock}}
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """;
        var compiled = Deployment.Compile(source, Tenant, Issuer, callers: []);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private static string MarketBriefPath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol");
    }

    [Fact]
    public async Task IndependentWorkItemsRunConcurrently()
    {
        // 'left' and 'right' share no data, so both model calls must be in flight together;
        // 'merge' needs both and starts only after they publish.
        var plan = Plan("""
            module demo.fan
            capability Look(topic: Text) -> Text { effects none }
            capability Merge(a: Text, b: Text) -> Text { effects none }
            agent Ag { role "r" provides Look, Merge }
            application Fan {
              input topic: Text
              objective Produce achievement {
                work left = Look(topic) by Ag
                work right = Look(topic) by Ag
                work merge = Merge(left.output, right.output) by Ag
              }
            }
            """);
        var gateway = new RendezvousGateway(expected: 2);
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-fan");

        var result = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "a topic")
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(2, gateway.MaxInFlight);
        Assert.Equal("merge", gateway.Order[^1]);
        Assert.Equal(["left", "right"], gateway.Order.Take(2).Order().ToArray());
        var state = await store.FindExecutionAsync(executionId);
        Assert.Equal(ExecutionPhase.Completed, state!.Phase);
        Assert.Equal(3, state.Steps.Count(s => s.Outcome == "completed"));
    }

    [Fact]
    public async Task ARunOfAFinishedExecutionChangesNothing()
    {
        var plan = Plan(Source);
        var (runner, store, _) = Runner(new RecordingGateway());
        var executionId = new ExecutionId("exec-finished");
        Assert.True((await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x")).Completed);
        var before = (await store.ExecutionEventsAsync(executionId)).Count;

        var again = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x");

        Assert.True(again.Completed, again.Failure);
        Assert.Equal(ExecutionPhase.Completed, again.State!.Phase);
        Assert.Equal(before, (await store.ExecutionEventsAsync(executionId)).Count);
    }

    [Fact]
    public async Task ACrashOnTheSecondItemResumesWithoutRepeatingTheFirst()
    {
        var plan = Plan("""
            module demo.brief

            capability GatherFindings(topic: Text) -> Text { effects none }
            capability ComposeBrief(findings: Text) -> Text { effects none }

            agent Researcher {
              role "You gather findings."
              provides GatherFindings
            }

            agent Writer {
              role "You write the brief."
              provides ComposeBrief
            }

            application MarketOnce {
              input topic: Text
              objective Produce achievement {
                work gather = GatherFindings(topic) by Researcher
                work compose = ComposeBrief(gather.output) by Writer
              }
            }
            """);
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        var (runner, store, pipeline) = Runner(gateway);
        var publishes = 0;
        runner.BeforePublish = () =>
        {
            publishes++;
            if (publishes == 2)
            {
                throw new InvalidOperationException("killed on the second publish");
            }
        };
        var executionId = new ExecutionId("exec-two-crash");
        var planned = Planned(plan);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), planned, "a topic"));
        Assert.Equal(2, gateway.CallCount);
        Assert.Single((await store.FindExecutionAsync(executionId))!.Artifacts);

        var resumed = await new LocalWorkRunner(pipeline, gateway).RunPlanAsync(
            Tenant, Issuer, executionId, new CorrelationId("corr"), planned, "a topic");

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(2, gateway.CallCount);
        Assert.Equal(2, (await store.FindExecutionAsync(executionId))!.Artifacts.Count);
        Assert.Equal("a short summary", (await store.FindExecutionAsync(executionId))!.Artifacts.Single(a => a.WorkItemName == "compose").Content);
    }

    [Fact]
    public void TheModelReceivesTheRoleTextNotItsSourceSpelling()
    {
        var plan = Plan("""
            module demo.quote
            capability Summarize(text: Text) -> Text { effects none }
            agent Summarizer {
              role "Don't guess.\nCite sources."
              provides Summarize
            }
            application Once {
              input text: Text
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """);

        Assert.Equal("Don't guess.\nCite sources.", Assert.Single(plan).Instruction);
    }

    [Fact]
    public async Task EveryCommandInARunHasItsOwnId()
    {
        var plan = Plan("""
            module demo.brief
            capability GatherFindings(topic: Text) -> Text { effects none }
            capability ComposeBrief(findings: Text) -> Text { effects none }
            agent Researcher { role "r" provides GatherFindings }
            agent Writer { role "w" provides ComposeBrief }
            application MarketOnce {
              input topic: Text
              objective Produce achievement {
                work gather = GatherFindings(topic) by Researcher
                work compose = ComposeBrief(gather.output) by Writer
              }
            }
            """);
        var (runner, store, _) = Runner(new RecordingGateway());
        var executionId = new ExecutionId("exec-causation");

        var result = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "a topic");

        Assert.True(result.Completed, result.Failure);
        var causes = (await store.ExecutionEventsAsync(executionId)).Select(e => e.CausationId).ToArray();
        Assert.Equal(causes.Length, causes.Distinct().Count());
    }

    [Fact]
    public void AnArgumentIsMatchedToADependencyByWholeName()
    {
        // 'regather.output' mentions regather, not gather.
        var input = WorkInputs.Resolve(
            ["regather.output"],
            ["gather", "regather"],
            "app input",
            new Dictionary<string, PublishedArtifact>
            {
                ["gather"] = new("gather", "t", "p", "gather out"),
                ["regather"] = new("regather", "t", "p", "regather out"),
            });

        Assert.Equal("regather out", input.Text);
        Assert.Equal(new ArtifactReference("regather", 1, ArtifactHash.Of("regather out")), Assert.Single(input.Sources));
    }

    [Fact]
    public async Task ConcurrentCommandsOnOneExecutionAllLandWithAGapFreeLog()
    {
        var (_, store, pipeline) = Runner(new RecordingGateway());
        var executionId = new ExecutionId("exec-contended");
        var sender = new CommandSender(pipeline);
        Assert.True((await sender.SendAsync(Command(executionId, "start", CommandTypes.StartExecution, null, new StartExecutionPayload("app")))).Accepted);

        // Every command starts from the same, soon stale, revision.
        var results = await Task.WhenAll(Enumerable.Range(1, 20).Select(n => Task.Run(() =>
            sender.SendAsync(Command(executionId, "step-" + n, CommandTypes.BeginStep, 1, new BeginStepPayload("item-" + n, 1))))));

        Assert.All(results, result => Assert.True(result.Accepted, result.Message));
        var events = await store.ExecutionEventsAsync(executionId);
        Assert.Equal(Enumerable.Range(1, 21).Select(n => (long)n), events.Select(e => e.Sequence));
        Assert.DoesNotContain(events, e => e.Type == EventTypes.CommandRejected);
    }

    [Fact]
    public async Task ConcurrentModelCallsCannotOverspendTheBudget()
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Issuer.Id],
            [
                new Grant(Tenant, Issuer.Id, AdmissionActions.StartExecution),
                new Grant(Tenant, Issuer.Id, AdmissionActions.ModelCall),
            ],
            modelCalls: [new ModelCallBudgetRule(1)]);
        var sender = new CommandSender(new AdmissionPipeline(store, catalog));
        var executionId = new ExecutionId("exec-budget-race");
        await sender.SendAsync(Command(executionId, "start", CommandTypes.StartExecution, null, new StartExecutionPayload("app")));

        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() =>
            sender.SendAsync(Command(executionId, "call-" + n, CommandTypes.BeginModelCall, 1, new BeginModelCallPayload("item-" + n, "pinned-1", "model:" + n))))));

        Assert.Single(results, result => result.Accepted);
        Assert.All(results.Where(r => !r.Accepted), r => Assert.Equal("budget-exhausted", r.Rule));
        Assert.Single((await store.FindExecutionAsync(executionId))!.ModelCalls);
    }

    [Fact]
    public async Task AGovernanceRefusalFailsTheExecution()
    {
        var plan = Plan(Source);
        var (runner, store) = GovernedRunner(new RecordingGateway(), new PolicyConstraint(AdmissionActions.PublishArtifact, AutonomyVerdict.Deny));
        var executionId = new ExecutionId("exec-refused");

        var result = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x");

        Assert.False(result.Completed);
        Assert.Equal("Policy denies this action.", result.Failure);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        var events = await store.ExecutionEventsAsync(executionId);
        Assert.Equal(EventTypes.ExecutionFailed, events[^1].Type);
        Assert.Contains("summarize", events[^1].PayloadJson, StringComparison.Ordinal);
        Assert.Contains("policy-deny", events[^1].PayloadJson, StringComparison.Ordinal);

        var again = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x");

        Assert.False(again.Completed);
        Assert.Equal("The execution is Failed.", again.Failure);
        Assert.Equal(events.Count, (await store.ExecutionEventsAsync(executionId)).Count);
    }

    [Fact]
    public async Task AFailedModelCallLeavesTheExecutionRunningForALaterRun()
    {
        var plan = Plan(Source);
        var (failing, store) = GovernedRunner(new FailingGateway("summarize"));
        var executionId = new ExecutionId("exec-transient");

        var first = await failing.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x");

        Assert.False(first.Completed);
        Assert.Equal(ExecutionPhase.Running, (await store.FindExecutionAsync(executionId))!.Phase);
        Assert.DoesNotContain(await store.ExecutionEventsAsync(executionId), e => e.Type == EventTypes.ExecutionFailed);

        var (healthy, _) = GovernedRunner(new RecordingGateway(), store: store);
        var resumed = await healthy.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x");

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(ExecutionPhase.Completed, resumed.State!.Phase);
    }

    [Fact]
    public async Task AResumeUsesTheStoredInputNotTheOneItWasGiven()
    {
        var plan = Plan(Source);
        var (failing, store) = GovernedRunner(new FailingGateway("summarize"));
        var executionId = new ExecutionId("exec-stored-input");
        Assert.False((await failing.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "first input")).Completed);

        var gateway = new RecordingGateway();
        var (healthy, _) = GovernedRunner(gateway, store: store);
        var resumed = await healthy.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "a different input");

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal("first input", Assert.Single(gateway.Requests).InputText);
        Assert.Equal("first input", resumed.State!.Input);
    }

    [Fact]
    public async Task ARefusalFailsTheExecutionEvenWhenAnotherItemFailedFirst()
    {
        // 'left' fails for a reason a later run can fix; 'right' is refused, which no run can fix.
        var plan = Plan("""
            module demo.fan
            capability Look(topic: Text) -> Text { effects none }
            agent Ag { role "r" provides Look }
            agent Denied { role "d" provides Look }
            application Fan {
              input topic: Text
              objective Produce achievement {
                work left = Look(topic) by Ag
                work right = Look(topic) by Denied
              }
            }
            """);
        var (runner, store) = GovernedRunner(new FailingGateway("left"));
        var executionId = new ExecutionId("exec-mixed");

        var result = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), Planned(plan), "x");

        Assert.False(result.Completed);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        Assert.Equal("default-deny", result.Rejection!.Rule);
        Assert.Contains("right", (await store.ExecutionEventsAsync(executionId))[^1].PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Agents Summarizer and Ag may call and publish; Denied is known and granted but has no
    /// autonomy, so its first model call is refused.
    /// </summary>
    private static (LocalWorkRunner Runner, InMemoryExecutionStore Store) GovernedRunner(
        IInferenceGateway gateway, PolicyConstraint? policy = null, InMemoryExecutionStore? store = null)
    {
        store ??= new InMemoryExecutionStore();
        var agents = new[] { "Summarizer", "Ag", "Denied" }.Select(name => new PrincipalId(name)).ToArray();
        var grants = new List<Grant>
        {
            new(Tenant, Issuer.Id, AdmissionActions.StartExecution),
            new(Tenant, Issuer.Id, AdmissionActions.RecordStep),
            new(Tenant, Issuer.Id, AdmissionActions.CompleteExecution),
            new(Tenant, Issuer.Id, AdmissionActions.FailExecution),
        };
        grants.AddRange(agents.SelectMany(agent => new[]
        {
            new Grant(Tenant, agent, AdmissionActions.ModelCall),
            new Grant(Tenant, agent, AdmissionActions.PublishArtifact),
        }));
        var autonomy = agents.Where(agent => agent.Value != "Denied").SelectMany(agent => new[]
        {
            new AutonomyConstraint(agent, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
            new AutonomyConstraint(agent, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
        });
        var catalog = new AdmissionCatalog([Issuer.Id, .. agents], grants, autonomy, policy is null ? null : [policy]);
        return (new LocalWorkRunner(new AdmissionPipeline(store, catalog), gateway), store);
    }

    /// <summary>Fails the model call for one work item, as an unreachable provider would; answers the rest.</summary>
    private sealed class FailingGateway(string failFor) : IInferenceGateway
    {
        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) =>
            request.WorkItemName == failFor
                ? Task.FromException<InferenceResponse>(new InferenceException("The provider did not answer."))
                : Task.FromResult(new InferenceResponse(request.OfferingId, TypedAnswers.For(request, "out:" + request.WorkItemName + (request.WorkItemName is "gather" or "compose" ? " [c1]." : ""))));
    }

    private static CommandEnvelope Command(ExecutionId executionId, string key, string type, long? revision, CommandPayload payload) => new(
        new CommandId("cmd-" + key),
        key,
        type,
        1,
        new SubjectRef(SubjectKinds.Execution, executionId.Value),
        revision,
        Issuer,
        Tenant,
        executionId,
        new CorrelationId("corr"),
        null,
        payload);

    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Issuer = new(new PrincipalId("aos-local"), CommandOrigin.System);

    private static (LocalWorkRunner Runner, InMemoryExecutionStore Store, AdmissionPipeline Pipeline) Runner(
        IInferenceGateway gateway, int maxFailedAttempts = StandardLoop.DefaultMaxFailedAttempts)
    {
        var store = new InMemoryExecutionStore();
        var known = new List<PrincipalId> { Issuer.Id };
        var grants = new List<Grant>
        {
            new(Tenant, Issuer.Id, AdmissionActions.StartExecution),
            new(Tenant, Issuer.Id, AdmissionActions.PublishArtifact),
            new(Tenant, Issuer.Id, AdmissionActions.ModelCall),
            new(Tenant, Issuer.Id, AdmissionActions.RecordStep),
            new(Tenant, Issuer.Id, AdmissionActions.CompleteExecution),
            new(Tenant, Issuer.Id, AdmissionActions.FailExecution),
        };
        var autonomy = new List<AutonomyConstraint>();
        foreach (var name in new[] { "Summarizer", "Researcher", "Writer", "Ag" })
        {
            var agent = new PrincipalId(name);
            known.Add(agent);
            grants.Add(new Grant(Tenant, agent, AdmissionActions.ModelCall));
            grants.Add(new Grant(Tenant, agent, AdmissionActions.PublishArtifact));
            autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.ModelCall, AutonomyVerdict.Allow));
            autonomy.Add(new AutonomyConstraint(agent, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow));
        }

        var catalog = new AdmissionCatalog(known, grants, autonomy);
        var pipeline = new AdmissionPipeline(store, catalog);
        var runner = new LocalWorkRunner(pipeline, gateway, maxFailedAttempts);
        return (runner, store, pipeline);
    }

    private static WorkStep Step(DeclaredWorkItem declared, string input, string offering) =>
        new(declared.ApplicationName, declared.WorkItemName, declared.Assignee, declared.Instruction, input, declared.ArtifactType, offering);

    private static IReadOnlyList<DeclaredWorkItem> Plan(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.ToString())));
        var plan = DeclaredWork.AchievementPlan(Lowering.Lower(module, checker.Binder));
        Assert.NotNull(plan);
        return plan;
    }

    private static PlannedWork[] Planned(IReadOnlyList<DeclaredWorkItem> plan) =>
        plan.Select(item => new PlannedWork(
            item.ApplicationName,
            item.WorkItemName,
            item.Assignee,
            item.Instruction,
            item.ArtifactType,
            "pinned-1",
            item.DependsOn,
            item.ArgumentSources)).ToArray();

    /// <summary>Fails the first <c>failures</c> calls, then answers like <see cref="RecordingGateway"/>.</summary>
    private sealed class FlakyGateway(int failures) : IInferenceGateway
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _calls) <= failures
                ? Task.FromException<InferenceResponse>(new InferenceException("provider is down"))
                : Task.FromResult(new InferenceResponse(request.OfferingId, TypedAnswers.For(request, "out:" + request.WorkItemName + (request.WorkItemName is "gather" or "compose" ? " [c1]." : ""))));
    }

    private sealed class RecordingGateway : IInferenceGateway
    {
        private readonly object _gate = new();
        private readonly List<InferenceRequest> _requests = [];

        public IReadOnlyList<InferenceRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            if (MarketBriefQuality.IsJudgeCall(request.WorkItemName))
            {
                return Task.FromResult(new InferenceResponse(request.OfferingId, MarketBriefQuality.JudgeAnswer, 0m));
            }

            lock (_gate)
            {
                _requests.Add(request);
            }

            return Task.FromResult(new InferenceResponse(request.OfferingId, TypedAnswers.For(request, "out:" + request.WorkItemName + (request.WorkItemName is "gather" or "compose" ? " [c1]." : ""))));
        }
    }

    /// <summary>Holds each call until <c>expected</c> calls are in flight at once, so it only finishes if they run concurrently.</summary>
    private sealed class RendezvousGateway(int expected) : IInferenceGateway
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _order = [];
        private int _inFlight;
        private int _arrived;

        public int MaxInFlight { get; private set; }

        public IReadOnlyList<string> Order
        {
            get
            {
                lock (_gate)
                {
                    return _order.ToArray();
                }
            }
        }

        public async Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            int arrival;
            lock (_gate)
            {
                _order.Add(request.WorkItemName);
                _inFlight++;
                MaxInFlight = Math.Max(MaxInFlight, _inFlight);
                arrival = ++_arrived;
                if (arrival == expected)
                {
                    _allArrived.SetResult();
                }
            }

            if (arrival <= expected)
            {
                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }

            lock (_gate)
            {
                _inFlight--;
            }

            return new InferenceResponse(request.OfferingId, TypedAnswers.For(request, "out:" + request.WorkItemName + (request.WorkItemName is "gather" or "compose" ? " [c1]." : "")));
        }
    }

    private static DeclaredWorkItem Compile()
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(Source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.ToString())));
        var work = DeclaredWork.FirstAchievement(Lowering.Lower(module, checker.Binder));
        Assert.NotNull(work);
        return work;
    }
    [Fact]
    public async Task MarketBriefFailsWhenAStoredVersionNoLongerMatchesItsHash()
    {
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var compiled = Deployment.Compile(File.ReadAllText(MarketBriefPath()), new TenantId("local"), host, callers: []);
        Assert.Null(compiled.Error);
        var deployment = compiled.Deployment!;

        var gateway = new RecordingGateway();
        var store = new InMemoryExecutionStore();
        var runner = new LocalWorkRunner(new AdmissionPipeline(new AlteredStore(store, "gather", "altered afterwards"), deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-altered");
        var result = await runner.RunPlanAsync(
            deployment.Tenant,
            deployment.Host,
            executionId,
            new CorrelationId("corr"),
            deployment.PlanWith("pinned-1"),
            "EU payments");

        Assert.False(result.Completed);
        Assert.Contains("fails its content hash", result.Failure);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        // compose's read of gather fails before it makes a model call, so only gather is called.
        Assert.Equal(["gather"], gateway.Requests.Select(request => request.WorkItemName).ToArray());
        var events = (await store.ExecutionEventsAsync(executionId)).Select(happened => happened.Type).ToArray();
        Assert.Contains(EventTypes.ArtifactIntegrityFailed, events);
        Assert.Equal(EventTypes.ExecutionFailed, events[^1]);
    }

    /// <summary>Shows one work item's stored content as altered in every state the store returns, leaving its hash as it was (ADR-0041).</summary>
    internal sealed class AlteredStore(IExecutionStore inner, string workItemName, string content) : IExecutionStore
    {
        public Task<long> GetEpochAsync(CancellationToken cancellationToken = default) => inner.GetEpochAsync(cancellationToken);

        public async Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) =>
            Altered(await inner.FindExecutionAsync(id, cancellationToken).ConfigureAwait(false));

        public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.FindIdempotencyAsync(tenant, idempotencyKey, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            inner.ExecutionEventsAsync(id, afterSequence, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
            inner.TenantRejectionsAsync(tenant, cancellationToken);

        public async Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default)
        {
            var outcome = await inner.CommitAsync(expectedEpoch, request, cancellationToken).ConfigureAwait(false);
            return outcome with { State = Altered(outcome.State) };
        }

        private ExecutionState? Altered(ExecutionState? state) => state is null
            ? null
            : state with { Artifacts = state.Artifacts.Select(artifact => artifact.WorkItemName == workItemName ? artifact with { Content = content } : artifact).ToArray() };
    }
    [Fact]
    public async Task AResumedRunReadsTheVersionItsStepPinnedNotTheLatest()
    {
        // compose's call fails on the first run, so its step stays open, pinned to gather version 1.
        var gateway = new FailOnceGateway("compose");
        var (runner, store, pipeline) = Runner(gateway);
        var executionId = new ExecutionId("exec-pinned");
        var plan = Planned(Plan(File.ReadAllText(MarketBriefPath())));
        var first = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), plan, "EU payments");
        Assert.False(first.Completed);
        var open = (await store.FindExecutionAsync(executionId))!;
        Assert.Equal(ExecutionPhase.Running, open.Phase);

        // gather is published again before the resume, so the latest version differs from the pinned one.
        var declaredType = plan.Single(item => item.WorkItemName == "gather").ArtifactType;
        var revised = await pipeline.SubmitAsync(Command(executionId, "revise-gather", CommandTypes.PublishArtifact, open.Revision,
            new PublishArtifactPayload("gather", declaredType, "pinned-1", "out:gather v2 [c1]", 2)));
        Assert.True(revised.Accepted, revised.Message);

        var resumed = await runner.RunPlanAsync(Tenant, Issuer, executionId, new CorrelationId("corr"), plan, "EU payments");

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(
            [new ArtifactReference("gather", 1, ArtifactHash.Of("out:gather [c1]."))],
            resumed.State!.Steps.Single(step => step.WorkItemName == "compose").Inputs!);
        Assert.Equal("out:gather [c1].", gateway.Requests.Last(request => request.WorkItemName == "compose").InputText);
    }

    /// <summary>Fails the first call for one work item, then answers like <see cref="FailingGateway"/>, and records every request.</summary>
    private sealed class FailOnceGateway(string failFor) : IInferenceGateway
    {
        private bool _failed;

        public List<InferenceRequest> Requests { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.WorkItemName == failFor && !_failed)
            {
                _failed = true;
                return Task.FromException<InferenceResponse>(new InferenceException("The provider did not answer."));
            }

            return Task.FromResult(new InferenceResponse(request.OfferingId, TypedAnswers.For(request, "out:" + request.WorkItemName + (request.WorkItemName is "gather" or "compose" ? " [c1]." : ""))));
        }
    }
}
