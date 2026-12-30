using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// The kernel's rules for repairing a rejected outcome (ADR-0063, points 10 to 15). Every command is sent straight to admission, so no
/// runner can hide a missing check. Each store runs all of it.
/// </summary>
public abstract class OutcomeRepairScenarios
{
    private const string Contract = "AnswersTheQuestion";
    private const string FirstRepair = "compose~repair-1";
    private static readonly TenantId Acme = new("acme");
    private static readonly ExecutionId Execution = new("exec-repair");
    private static readonly OutcomeDeclaration Outcome = new("report", "compose", Contract, MaxRepairs: 1);

    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly Principal Engine = new(new PrincipalId("aos-quality"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Editor = new(new PrincipalId("Editor"), CommandOrigin.Agent);
    private static readonly Principal Person = new(new PrincipalId("corp:editor"), CommandOrigin.Human);

    private int _key;

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    [Fact]
    public async Task AnAdmittedRepairAddsOneWorkItemAndChangesNoOther()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);

        await Admitted(pipeline, rejected, Host, Repair(rejected));

        var state = await Current();
        var repair = Assert.Single(state.Repairs!);
        Assert.Equal(
            new RepairWorkItem(FirstRepair, "compose", RepairKinds.Revise, 1, "Writer", Version("compose", 1, "report 1"), repair.Criteria), repair);
        Assert.Equal(["Complete"], repair.Criteria);
        Assert.Equal((repair, 0), (state.OpenRepair, state.DepthOf(FirstRepair)));
        Assert.Equal((ExecutionPhase.Running, OutcomeAcceptance.Rejected, rejected.Revision + 1), (state.Phase, state.Acceptance, state.Revision));
        Assert.Equal(rejected.Steps.Select(step => (step.WorkItemName, step.Outcome)), state.Steps.Select(step => (step.WorkItemName, step.Outcome)));
        Assert.Equal(rejected.Artifacts, state.Artifacts);
        Assert.Equal(rejected.ModelCalls.Count, state.ModelCalls.Count);
        Assert.Empty(state.SplitItems ?? []);
    }

    [Fact]
    public async Task TheRepairEventNamesWhatItAnswersAndWhoReadTheReplacedVersion()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);

        await Admitted(pipeline, rejected, Host, Repair(rejected) with { Need = new RepairNeed(3, 0.25m, 9000) });

        var added = (await Reopen().ExecutionEventsAsync(Execution))[^1];
        Assert.Equal((EventTypes.WorkItemRepair, Host.Id), (added.Type, added.Actor.Id));
        Assert.Equal(
            $$$"""{"workItemName":"compose~repair-1","origin":"remediation","kind":"revise","target":"compose","agent":"Writer","round":1,"maxRounds":1,"contract":"AnswersTheQuestion","answers":{"version":1,"contentHash":"{{{ArtifactHash.Of("report 1")}}}"},"criteria":["Complete"],"need":{"modelCalls":3,"usd":0.25,"tokens":9000},"readBy":["translate"]}""",
            added.PayloadJson);
    }

    [Fact]
    public async Task TheRepairPublishesTheNextVersionAndAnAcceptedOneCompletesTheExecution()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);

        var repaired = await Repaired(pipeline, rejected);
        Assert.Equal((OutcomeAcceptance.NotEvaluated, 2, null), (repaired.Acceptance, repaired.OutcomeArtifact!.Version, repaired.OpenRepair));
        await Refused("outcome-not-accepted", pipeline, repaired, Host, new CompleteExecutionPayload());
        var accepted = await Judge(pipeline, await Current(), QualityOutcomes.Passed);
        await Admitted(pipeline, accepted, Host, new CompleteExecutionPayload());

        var state = await Current();
        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted), (state.Phase, state.Acceptance));
        Assert.Equal(
            ["compose 1", "compose 2", "gather 1", "translate 1"],
            state.Artifacts.Select(artifact => $"{artifact.WorkItemName} {artifact.Version}").Order(StringComparer.Ordinal));
        Assert.Equal("report 1", state.Artifacts.Single(artifact => artifact is { WorkItemName: "compose", Version: 1 }).Content);
        // Only the repair called a model again.
        Assert.Equal(
            ["compose", FirstRepair, "gather", "translate"],
            state.ModelCalls.Select(call => call.WorkItemName).Order(StringComparer.Ordinal));
        Assert.Equal(["compose", FirstRepair, "gather", "translate"], state.Steps.Select(step => step.WorkItemName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NoRepairIsAdmittedAfterTheDeclaredRounds(int rounds)
    {
        var pipeline = Pipeline();
        var state = await Rejected(pipeline, Outcome with { MaxRepairs = rounds });
        for (var round = 1; round <= rounds; round++)
        {
            state = await Judge(pipeline, await Repaired(pipeline, state), QualityOutcomes.Failed);
        }

        state = await Refused("repair-limit", pipeline, state, Host, Repair(state));

        var refusal = (await Reopen().ExecutionEventsAsync(Execution))[^1];
        Assert.Equal(EventTypes.CommandRejected, refusal.Type);
        Assert.Contains("repair-limit", refusal.PayloadJson, StringComparison.Ordinal);
        await Admitted(pipeline, state, Host, new FailExecutionPayload("The outcome did not pass and no repair is left."));

        // The execution ends, says why, and its last version can still be read.
        var ended = await Current();
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Rejected), (ended.Phase, ended.Acceptance));
        Assert.Equal((rounds + 1, $"report {rounds + 1}"), (ended.OutcomeArtifact!.Version, ended.OutcomeArtifact.Content));
        Assert.Equal(Enumerable.Range(1, rounds).Select(round => ($"compose~repair-{round}", round, round)),
            ended.Repairs!.Select(repair => (repair.WorkItemName, repair.Round, repair.Answers.Version)));
    }

    [Fact]
    public async Task AnOutcomeWhoseContractAllowsNoRepairGetsNone()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline, Outcome with { MaxRepairs = 0 });

        var state = await Refused("repair-limit", pipeline, rejected, Host, Repair(rejected));

        Assert.Empty(state.Repairs ?? []);
    }

    [Fact]
    public async Task TheRecordedNumberOfRepairsCountsAfterALaterDeploymentAllowsMore()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline, Outcome with { MaxRepairs = 0 });

        // A new host, whose application now allows repairs, starts the same execution again with the key a resumed run uses.
        var resumed = await Pipeline().SubmitAsync(Command("start", null, Host, new StartExecutionPayload("Research", "Is it safe?", Outcome: Outcome with { MaxRepairs = 5 })));

        Assert.True(resumed.Accepted, resumed.Message);
        Assert.Equal(0, (await Current()).Outcome!.MaxRepairs);
        await Refused("repair-limit", pipeline, rejected, Host, Repair(rejected));
    }

    /// <summary>Three calls were made when the repair is asked for. They cost 0.30 USD and used 3,000 tokens.</summary>
    [Theory]
    [InlineData("calls", 5, null, null, null)]
    [InlineData("calls", 4, null, null, "budget-exhausted")]
    [InlineData("money", null, 0.70, null, null)]
    [InlineData("money", null, 0.69, null, "money-exhausted")]
    [InlineData("tokens", null, null, 7000L, null)]
    [InlineData("tokens", null, null, 6999L, "tokens-exhausted")]
    [InlineData("money not stated", null, 100.0, null, "budget-unevaluable")]
    [InlineData("tokens not stated", null, null, 1000000L, "budget-unevaluable")]
    public async Task ARepairMustFitWhatTheBudgetHasLeft(string what, int? calls, double? usd, long? tokens, string? refusal)
    {
        var pipeline = Pipeline(
            modelCalls: calls is null ? null : [new ModelCallBudgetRule(calls)],
            money: usd is null ? null : [new MoneyBudgetRule((decimal)usd.Value)],
            tokens: tokens is null ? null : [new TokenBudgetRule(tokens)]);
        var rejected = await Rejected(pipeline);
        var need = new RepairNeed(2, what == "money not stated" ? null : 0.40m, what == "tokens not stated" ? null : 4000);

        var result = await pipeline.SubmitAsync(Command("repair", rejected.Revision, Host, Repair(rejected) with { Need = need }));

        Assert.Equal((refusal is null, refusal ?? "applied"), (result.Accepted, result.Rule));
        var state = await Current();
        Assert.Equal(refusal is null ? 1 : 0, state.Repairs?.Count ?? 0);
        if (refusal is not null)
        {
            Assert.Equal((AdmissionStage.Budget, "budget"), (result.DecidingStage, result.RejectionCode));
            Assert.Contains(refusal, (await Reopen().ExecutionEventsAsync(Execution))[^1].PayloadJson, StringComparison.Ordinal);
            await Admitted(pipeline, state, Host, new FailExecutionPayload("The outcome did not pass and a repair does not fit the budget."));
            Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Rejected), ((await Current()).Phase, (await Current()).Acceptance));
        }
    }

    [Fact]
    public async Task ARepairThatAsksForEveryCallThereIsDoesNotFit()
    {
        var pipeline = Pipeline(modelCalls: [new ModelCallBudgetRule(int.MaxValue)]);
        var rejected = await Rejected(pipeline);

        var result = await pipeline.SubmitAsync(Command("repair", rejected.Revision, Host, Repair(rejected) with { Need = new RepairNeed(int.MaxValue) }));

        Assert.Equal((false, "budget-exhausted"), (result.Accepted, result.Rule));
    }

    [Theory]
    [InlineData(null, "verdict-not-current")]
    [InlineData(QualityOutcomes.Passed, "verdict-not-failed")]
    [InlineData(QualityOutcomes.Inconclusive, "verdict-not-failed")]
    public async Task OnlyAFailedVerdictIsRepaired(string? verdict, string rule)
    {
        var pipeline = Pipeline();
        var state = await Finished(pipeline, Outcome);
        if (verdict is not null)
        {
            state = await Judge(pipeline, state, verdict);
        }

        state = await Refused(rule, pipeline, state, Host, Repair(state));

        Assert.Empty(state.Repairs ?? []);
    }

    [Fact]
    public async Task ARepairAnswersTheVerdictOnTheCurrentVersion()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline, Outcome with { MaxRepairs = 5 });
        var first = Repair(rejected);
        rejected = await Refused("verdict-not-current", pipeline, rejected, Host, first with { Answers = first.Answers with { Version = 2 } });
        rejected = await Refused("verdict-not-current", pipeline, rejected, Host, first with { Answers = Version("compose", 1, "another report") });

        var second = await Repaired(pipeline, rejected);
        second = await Refused("verdict-not-current", pipeline, second, Host, first);
        second = await Judge(pipeline, second, QualityOutcomes.Failed);
        second = await Refused("verdict-not-current", pipeline, second, Host, first);

        Assert.Single(second.Repairs!);
        Assert.Equal(2, (await Admitted(pipeline, second, Host, Repair(second))).Repairs!.Count);
    }

    [Fact]
    public async Task ARepairAddressesEveryFailedCriterionAndNoOther()
    {
        var pipeline = Pipeline();
        var finished = await Finished(pipeline, Outcome);
        var rejected = await Admitted(pipeline, finished, Engine, Verdict(finished, QualityOutcomes.Failed) with
        {
            NotPassed = ["Complete", "Cited", "Clear"],
            Results =
            [
                Result("Complete", QualityOutcomes.Failed), Result("Cited", QualityOutcomes.Failed), Result("Clear", QualityOutcomes.Inconclusive),
                Result("Short", QualityOutcomes.Failed, mandatory: false), Result("InScope", QualityOutcomes.Passed),
            ],
        });
        var repair = Repair(rejected);

        foreach (var criteria in new string[][] { ["Complete"], ["Complete", "Cited"], ["Complete", "Cited", "Short", "Clear"], ["Complete", "Cited", "Short", "InScope"], ["Another"] })
        {
            rejected = await Refused("repair-criteria", pipeline, rejected, Host, repair with { Criteria = criteria });
        }

        await Admitted(pipeline, rejected, Host, repair with { Criteria = ["Cited", "Complete", "Short"] });
        Assert.Equal(["Cited", "Complete", "Short"], (await Current()).Repairs!.Single().Criteria);
    }

    [Fact]
    public async Task OnlyTheRuntimeAsksForARepair()
    {
        Grant[] grants = [new Grant(Acme, Writer.Id, AdmissionActions.WorkRepair), new Grant(Acme, Person.Id, AdmissionActions.WorkRepair)];
        var granted = Pipeline(grants: grants, autonomy: [new AutonomyConstraint(Writer.Id, AdmissionActions.WorkRepair, AutonomyVerdict.Allow)]);
        var rejected = await Rejected(granted);

        // No grant lets an agent or a person ask for one.
        rejected = await Refused("repair-not-runtime", granted, rejected, Writer, Repair(rejected));
        rejected = await Refused("repair-not-runtime", granted, rejected, Person, Repair(rejected));

        // Without a grant nobody else is even told whether one would be possible, and the judge has none.
        foreach (var issuer in new[] { Writer, Editor, Person, Engine })
        {
            var refused = await Pipeline().SubmitAsync(Command($"other-{++_key}", rejected.Revision, issuer, Repair(rejected)));
            Assert.Equal((false, AdmissionStage.Permission), (refused.Accepted, refused.DecidingStage));
        }

        Assert.Empty((await Current()).Repairs ?? []);
        Assert.Equal([Writer.Id, Person.Id],
            (await Reopen().ExecutionEventsAsync(Execution)).Where(happened => happened.Type == EventTypes.CommandRejected).Select(happened => happened.Actor.Id));
    }

    [Fact]
    public async Task ARepairRevisesTheWorkItemThatProducedTheOutcome()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);
        var repair = Repair(rejected);

        rejected = await Refused("repair-target", pipeline, rejected, Host, repair with { Target = "gather" });
        rejected = await Refused("repair-target", pipeline, rejected, Host, repair with { Answers = Version("gather", 1, "gather 1") });

        Assert.Empty(rejected.Repairs ?? []);
    }

    [Fact]
    public async Task AnExecutionWithoutAnOutcomeContractIsNotRepaired()
    {
        var pipeline = Pipeline();
        var finished = await Finished(pipeline, new OutcomeDeclaration("report", "compose"));

        await Refused("outcome-contract-missing", pipeline, finished, Host, Repair(finished));
    }

    [Fact]
    public async Task OneRepairRunsAtATimeAfterAllOtherWork()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline, Outcome with { MaxRepairs = 5 });
        rejected = await Admitted(pipeline, rejected, Host, new BeginStepPayload("late", 1, Agent: "Writer"));
        rejected = await Refused("work-unfinished", pipeline, rejected, Host, Repair(rejected));
        rejected = await Finish(pipeline, rejected, "late", "late", "late 1", 1);

        var first = await Admitted(pipeline, rejected, Host, Repair(rejected));
        first = await Refused("work-unfinished", pipeline, first, Host, Repair(first));
        first = await Admitted(pipeline, first, Host, new BeginStepPayload(FirstRepair, 1, Agent: "Writer"));
        first = await Refused("work-unfinished", pipeline, first, Host, Repair(first));

        Assert.Single(first.Repairs!);
    }

    [Fact]
    public async Task TheSameRepairSentTwiceIsAddedOnce()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);
        var command = Command("repair-once", rejected.Revision, Host, Repair(rejected));

        var first = await pipeline.SubmitAsync(command);
        var second = await Pipeline().SubmitAsync(command);

        Assert.True(first.Accepted && second.Accepted, second.Message);
        var state = await Current();
        Assert.Single(state.Repairs!);
        Assert.Equal(rejected.Revision + 1, state.Revision);
    }

    [Fact]
    public async Task ARepairRunsUnderTheAgentThatProducedTheOutcome()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);
        var admitted = await Admitted(pipeline, rejected, Host, Repair(rejected));

        admitted = await Refused("repair-agent", pipeline, admitted, Host, new BeginStepPayload(FirstRepair, 1, Agent: "Editor"));
        admitted = await Refused("repair-agent", pipeline, admitted, Host, new BeginStepPayload(FirstRepair, 1));

        Assert.Equal("Writer", (await Admitted(pipeline, admitted, Host, new BeginStepPayload(FirstRepair, 1, Agent: "Writer"))).Steps[^1].Agent);
    }

    [Fact]
    public async Task ATargetWhoseAgentIsNotRecordedCannotBeRepaired()
    {
        var pipeline = Pipeline();
        var state = await Start(pipeline, Outcome);
        state = await Admitted(pipeline, state, Host, new BeginStepPayload("compose", 1));
        state = await Judge(pipeline, await Finish(pipeline, state, "compose", "compose", "report 1", 1), QualityOutcomes.Failed);

        await Refused("repair-agent-unknown", pipeline, state, Host, Repair(state));
    }

    [Fact]
    public async Task ARepairDoesNotTakeTheNameOfOtherWork()
    {
        var pipeline = Pipeline();
        var state = await Finished(pipeline, Outcome);
        state = await Admitted(pipeline, state, Host, new BeginStepPayload(FirstRepair, 1, Agent: "Editor"));
        state = await Judge(pipeline, await Finish(pipeline, state, FirstRepair, FirstRepair, "not a repair", 1), QualityOutcomes.Failed);

        await Refused("repair-name-taken", pipeline, state, Host, Repair(state));
    }

    /// <summary>AC-6: the repair's agent has the rules it had for the original work item, and no other agent can act in its place.</summary>
    [Fact]
    public async Task AnActionTheAgentMayNotTakeIsRefusedInARepairToo()
    {
        var pipeline = Pipeline();
        var state = await Start(pipeline, Outcome);
        state = await Admitted(pipeline, state, Host, new BeginStepPayload("compose", 1, Agent: "Writer"));
        var original = await Forbidden("compose");
        state = await Finish(pipeline, await Current(), "compose", "compose", "report 1", 1);
        state = await Judge(pipeline, state, QualityOutcomes.Failed);
        state = await Admitted(pipeline, state, Host, Repair(state));
        await Admitted(pipeline, state, Host, new BeginStepPayload(FirstRepair, 1, Agent: "Writer"));

        var inRepair = await Forbidden(FirstRepair);

        Assert.Equal(
            [
                (AdmissionStage.Autonomy, "autonomy-deny"), (AdmissionStage.Autonomy, "default-deny"),
                (AdmissionStage.Autonomy, "autonomy-deny"), (AdmissionStage.StateValidity, "run-not-assignee"),
            ], original);
        Assert.Equal(original, inRepair);

        async Task<(AdmissionStage, string)[]> Forbidden(string workItem)
        {
            var answers = new List<(AdmissionStage, string)>();
            foreach (var (issuer, payload) in new (Principal, CommandPayload)[]
            {
                (Writer, new InvokeCapabilityPayload(workItem, "Publish", "write.external", $"{workItem}:1")),
                (Writer, new ProposeSplitPayload(workItem, [new SplitItemProposal("part", "Write one part.")], CallKey: $"{workItem}:2")),
                (Writer, new RunCommandPayload(workItem, "Release", CallKey: $"{workItem}:3")),
                (Editor, new RunCommandPayload(workItem, "Release", CallKey: $"{workItem}:4")),
            })
            {
                var refused = await pipeline.SubmitAsync(Command($"forbidden-{++_key}", (await Current()).Revision, issuer, payload));
                Assert.False(refused.Accepted);
                answers.Add((refused.DecidingStage, refused.Rule));
            }

            return [.. answers];
        }
    }

    [Fact]
    public async Task OnlyTheOpenRepairReplacesARejectedOutcome()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);
        var next = new PublishArtifactPayload("compose", "Text", "pinned-1", "report 2", 2);

        rejected = await Refused("repair-required", pipeline, rejected, Writer, next);
        var admitted = await Admitted(pipeline, rejected, Host, Repair(rejected));
        admitted = await Refused("repair-required", pipeline, admitted, Writer, next);
        admitted = await Admitted(pipeline, admitted, Host, new BeginStepPayload(FirstRepair, 1, Agent: "Writer"));
        admitted = await Refused("repair-required", pipeline, admitted, Editor, next);
        admitted = await Refused("repair-artifact", pipeline, admitted, Writer, next with { WorkItemName = FirstRepair, Version = 1 });
        admitted = await Refused("artifact-missing", pipeline, admitted, Host, new CompleteStepPayload(FirstRepair));

        // One repair publishes one version, and nothing adds another before or after that one is judged.
        var another = next with { Version = 3, Content = "report 3" };
        var published = await Refused("repair-required", pipeline, await Admitted(pipeline, admitted, Writer, next), Writer, another);
        published = await Admitted(pipeline, published, Host, new CompleteStepPayload(FirstRepair));
        Assert.Null(published.OpenRepair);
        published = await Refused("repair-required", pipeline, published, Writer, another);
        published = await Judge(pipeline, published, QualityOutcomes.Passed);
        published = await Refused("repair-required", pipeline, published, Writer, another);
        await Admitted(pipeline, published, Host, new CompleteExecutionPayload());
    }

    [Fact]
    public async Task AnOutcomeThatCouldNotBeJudgedIsNotReplaced()
    {
        var pipeline = Pipeline();
        var unclear = await Judge(pipeline, await Finished(pipeline, Outcome), QualityOutcomes.Inconclusive);

        await Refused("repair-required", pipeline, unclear, Writer, new PublishArtifactPayload("compose", "Text", "pinned-1", "report 2", 2));
    }

    [Fact]
    public async Task ARejectedOutcomeWithAnOpenRepairDoesNotComplete()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);
        var admitted = await Admitted(pipeline, rejected, Host, Repair(rejected));

        await Refused("outcome-not-accepted", pipeline, admitted, Host, new CompleteExecutionPayload());
    }

    [Fact]
    public async Task AnEndedExecutionIsNotRepaired()
    {
        var pipeline = Pipeline();
        var ended = await Admitted(pipeline, await Rejected(pipeline), Host, new FailExecutionPayload("The outcome did not pass."));

        await Refused("phase-disallows", pipeline, ended, Host, Repair(ended));
    }

    [Fact]
    public async Task ARepairSaysCompletelyWhatItIs()
    {
        var pipeline = Pipeline();
        var rejected = await Rejected(pipeline);
        var good = Repair(rejected);
        (string Rule, ProposeRepairPayload Repair)[] wrong =
        [
            ("artifact-reference", good with { Answers = null! }),
            ("artifact-reference", good with { Answers = good.Answers with { Version = 0 } }),
            ("artifact-reference", good with { Answers = good.Answers with { ContentHash = " " } }),
            ("work-item-name", good with { Answers = good.Answers with { WorkItemName = "" } }),
            ("work-item-name", good with { Target = " " }),
            ("repair-kind", good with { Kind = "replan" }),
            ("criterion", good with { Criteria = null! }),
            ("criterion", good with { Criteria = [] }),
            ("criterion", good with { Criteria = ["Complete", "Complete"] }),
            ("criterion", good with { Criteria = [""] }),
            ("repair-need", good with { Need = null! }),
            ("repair-need", good with { Need = new RepairNeed(0) }),
            ("repair-need", good with { Need = new RepairNeed(1, Usd: -0.01m) }),
            ("repair-need", good with { Need = new RepairNeed(1, Tokens: -1) }),
        ];

        foreach (var (rule, repair) in wrong)
        {
            var refused = await pipeline.SubmitAsync(Command($"wrong-{++_key}", rejected.Revision, Host, repair));
            Assert.Equal((false, AdmissionStage.Envelope, rule), (refused.Accepted, refused.DecidingStage, refused.Rule));
        }

        Assert.Empty((await Current()).Repairs ?? []);
    }

    [Theory]
    [InlineData(Contract, -1)]
    [InlineData(null, 1)]
    public async Task AnExecutionStartsOnlyWithARepairLimitThatCanHold(string? contract, int repairs)
    {
        var refused = await Pipeline().SubmitAsync(Command(
            "start", null, Host, new StartExecutionPayload("Research", "Is it safe?", Outcome: new OutcomeDeclaration("report", "compose", contract, repairs))));

        Assert.Equal((false, "outcome-repairs"), (refused.Accepted, refused.Rule));
    }

    [Fact]
    public async Task TheFirstEventNamesTheRepairLimit()
    {
        await Start(Pipeline(), Outcome with { MaxRepairs = 2 });

        Assert.Equal(Outcome with { MaxRepairs = 2 }, (await Current()).Outcome);
        Assert.Equal(
            """{"applicationName":"Research","input":"Is it safe?","outcome":{"name":"report","workItemName":"compose","contract":"AnswersTheQuestion","maxRepairs":2}}""",
            (await Reopen().ExecutionEventsAsync(Execution))[0].PayloadJson);
    }

    private AdmissionPipeline Pipeline(
        IEnumerable<Grant>? grants = null, IEnumerable<AutonomyConstraint>? autonomy = null, IEnumerable<ModelCallBudgetRule>? modelCalls = null,
        IEnumerable<MoneyBudgetRule>? money = null, IEnumerable<TokenBudgetRule>? tokens = null) =>
        new(Reopen(), new AdmissionCatalog(
            [Host.Id, Engine.Id, Writer.Id, Editor.Id, Person.Id],
            [
                .. new[]
                {
                    AdmissionActions.StartExecution, AdmissionActions.CompleteExecution, AdmissionActions.FailExecution, AdmissionActions.RecordStep,
                    AdmissionActions.WorkRepair,
                }.Select(action => new Grant(Acme, Host.Id, action)),
                .. new[] { Writer, Editor }.SelectMany(agent => new[]
                {
                    AdmissionActions.PublishArtifact, AdmissionActions.ModelCall, AdmissionActions.CapabilityInvoke, AdmissionActions.WorkSplit,
                    AdmissionActions.CommandRun,
                }.Select(action => new Grant(Acme, agent.Id, action))),
                new Grant(Acme, Engine.Id, AdmissionActions.QualityVerdict),
                .. grants ?? [],
            ],
            [
                .. new[] { Writer, Editor }.SelectMany(agent => new[]
                {
                    new AutonomyConstraint(agent.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
                    new AutonomyConstraint(agent.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                }),
                new AutonomyConstraint(Writer.Id, AdmissionActions.InvokeTool("Publish"), AutonomyVerdict.Deny),
                new AutonomyConstraint(Writer.Id, AdmissionActions.RunCommand("Release"), AutonomyVerdict.Deny),
                new AutonomyConstraint(Editor.Id, AdmissionActions.RunCommand("Release"), AutonomyVerdict.Allow),
                .. autonomy ?? [],
            ], modelCalls: modelCalls, money: money, tokens: tokens, commands: [new DeclaredCommand("Release", "shop", [], [])]));

    private async Task<ExecutionState> Current() => (await Reopen().FindExecutionAsync(Execution))!;

    private static async Task<ExecutionState> Start(AdmissionPipeline pipeline, OutcomeDeclaration? outcome)
    {
        var started = await pipeline.SubmitAsync(Command("start", null, Host, new StartExecutionPayload("Research", "Is it safe?", Outcome: outcome)));
        Assert.True(started.Accepted, started.Message);
        return started.State!;
    }

    /// <summary>All work is finished and nothing is judged: gather, then compose, which produces the outcome, then translate, which reads it.</summary>
    private async Task<ExecutionState> Finished(AdmissionPipeline pipeline, OutcomeDeclaration outcome)
    {
        var state = await Work(pipeline, await Start(pipeline, outcome), "gather", "gather 1");
        state = await Work(pipeline, state, "compose", "report 1", Version("gather", 1, "gather 1"));
        return await Work(pipeline, state, "translate", "translate 1", Version("compose", 1, "report 1"));
    }

    private async Task<ExecutionState> Rejected(AdmissionPipeline pipeline, OutcomeDeclaration? outcome = null) =>
        await Judge(pipeline, await Finished(pipeline, outcome ?? Outcome), QualityOutcomes.Failed);

    private async Task<ExecutionState> Work(AdmissionPipeline pipeline, ExecutionState state, string workItem, string content, params ArtifactReference[] inputs)
    {
        state = await Admitted(pipeline, state, Host, new BeginStepPayload(workItem, 1, inputs, "Writer"));
        return await Finish(pipeline, state, workItem, workItem, content, 1);
    }

    /// <summary>Finishes an open step: one answered model call, which cost 0.10 USD and used 1,000 tokens, and one published version.</summary>
    private async Task<ExecutionState> Finish(AdmissionPipeline pipeline, ExecutionState state, string workItem, string artifact, string content, int version)
    {
        state = await Admitted(pipeline, state, Writer, new BeginModelCallPayload(workItem, "pinned-1", $"model:{workItem}", ReserveUsd: 0.10m, ReserveTokens: 1000));
        state = await Admitted(pipeline, state, Writer, new CompleteModelCallPayload(workItem, "pinned-1", content, ActualUsd: 0.10m, ActualTokens: 1000));
        state = await Admitted(pipeline, state, Writer, new PublishArtifactPayload(artifact, "Text", "pinned-1", content, version));
        return await Admitted(pipeline, state, Host, new CompleteStepPayload(workItem));
    }

    /// <summary>One whole repair of a rejected outcome: it is admitted, its step runs, and the next version is published and not judged.</summary>
    private async Task<ExecutionState> Repaired(AdmissionPipeline pipeline, ExecutionState rejected)
    {
        var state = await Admitted(pipeline, rejected, Host, Repair(rejected));
        var repair = state.OpenRepair!;
        var version = repair.Answers.Version + 1;
        state = await Admitted(pipeline, state, Host, new BeginStepPayload(repair.WorkItemName, 1, [repair.Answers], repair.Agent));
        return await Finish(pipeline, state, repair.WorkItemName, "compose", $"report {version}", version);
    }

    private static ProposeRepairPayload Repair(ExecutionState state)
    {
        var artifact = state.LatestArtifact("compose")!;
        return new ProposeRepairPayload(
            new ArtifactReference("compose", artifact.Version, artifact.ContentHash), ["Complete"], RepairKinds.Revise, "compose", new RepairNeed(2));
    }

    private static ArtifactReference Version(string workItem, int version, string content) => new(workItem, version, ArtifactHash.Of(content));

    private Task<ExecutionState> Judge(AdmissionPipeline pipeline, ExecutionState state, string outcome) =>
        Admitted(pipeline, state, Engine, Verdict(state, outcome));

    private static RecordOutcomeVerdictPayload Verdict(ExecutionState state, string outcome)
    {
        var artifact = state.LatestArtifact("compose")!;
        return new RecordOutcomeVerdictPayload(
            new ArtifactReference("compose", artifact.Version, artifact.ContentHash), Contract, outcome,
            outcome == QualityOutcomes.Passed ? [] : ["Complete"], [Result("Complete", outcome)]);
    }

    private static OutcomeCriterionResult Result(string criterion, string outcome, bool mandatory = true) =>
        new(criterion, outcome, mandatory, 0.75m, ">=", 0.8m, 0.9m, "One region is missing.", ["Missing: UK"]);

    private async Task<ExecutionState> Admitted(AdmissionPipeline pipeline, ExecutionState state, Principal issuer, CommandPayload payload)
    {
        var result = await pipeline.SubmitAsync(Command($"{payload.GetType().Name}-{++_key}", state.Revision, issuer, payload));
        Assert.True(result.Accepted, $"{payload.GetType().Name}: {result.Rule}: {result.Message}");
        return result.State!;
    }

    /// <summary>Sends a command that admission must refuse for its state, and returns the execution with the refusal in its log.</summary>
    private async Task<ExecutionState> Refused(string rule, AdmissionPipeline pipeline, ExecutionState state, Principal issuer, CommandPayload payload)
    {
        var result = await pipeline.SubmitAsync(Command($"{payload.GetType().Name}-{++_key}", state.Revision, issuer, payload));
        Assert.Equal((false, AdmissionStage.StateValidity, rule), (result.Accepted, result.DecidingStage, result.Rule));
        return result.State!;
    }

    private static CommandEnvelope Command(string key, long? revision, Principal issuer, CommandPayload payload) =>
        new(new CommandId("cmd-" + key), key, payload.GetType().Name[..^"Payload".Length], 1, new SubjectRef(SubjectKinds.Execution, Execution.Value),
            revision, issuer, Acme, Execution, new CorrelationId("corr-1"), null, payload);
}
