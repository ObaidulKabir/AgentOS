using System.Collections.Concurrent;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Resources;
using AgentOS.Runtime.Services;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// Runs under an application's <c>money</c> limit (ADR-0069): each call reserves its share or what is left, and waits for running calls
/// before it is refused. A first answer that does not fit its type makes an item call again. Each store runs all of it.
/// </summary>
public abstract class MoneyBudgetScenarios
{
    private const string Wrong = "No JSON.";
    private const string Right = """{"text":"Done."}""";
    private const string OneItem = "work one = Make(topic) by First";
    private const string OneAfterTheOther = OneItem + "\n    work two = Improve(one.output) by Second";
    private const string AtTheSameTime = OneItem + "\n    work two = Make(topic) by Second";

    private const string SameAgentTwice = OneItem + "\n    work two = Make(topic) by First";

    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    /// <summary>How many commits lie between two of the points at which a host is stopped.</summary>
    protected virtual int StopsAtEvery => 1;

    private ExecutionId Execution { get; set; } = new("exec-money");

    [Theory]
    [InlineData(OneItem)]
    [InlineData(OneAfterTheOther)]
    [InlineData(AtTheSameTime)]
    [InlineData(SameAgentTwice)]
    public async Task CheapCallsLeaveRoomForNewTries(string work)
    {
        var provider = new Provider(async (_, call) =>
        {
            await Task.Delay(100);
            return new(call == 1 ? Wrong : Right, 0.001m);
        });

        var (result, state) = await Run(Deploy(work), provider);

        Assert.True(result.Completed, result.Failure);
        Assert.All(state.ModelCalls.GroupBy(call => call.WorkItemName), calls => Assert.Equal(2, calls.Count()));
        Assert.DoesNotContain(await Events(), item => item.Type == EventTypes.CommandRejected);
    }

    [Fact]
    public async Task ACallReservesItsShareUntilLessIsLeft()
    {
        var provider = new Provider((_, call) => Task.FromResult(new Reply(call < 3 ? Wrong : Right, 3m)));

        var (result, state) = await Run(Deploy(OneItem), provider);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([10m, 7m, 4m], Reserved(state, "one"));
    }

    [Fact]
    public async Task ACallWaitsForTheMoneyThatARunningCallGivesBack()
    {
        // Item one spends 4 USD while item two holds 5 USD. 1 USD is left, less than item one's call cost, until item two's call has ended.
        var firstAnswered = new TaskCompletionSource();
        var provider = new Provider(async (item, call) =>
        {
            if (item == "one")
            {
                firstAnswered.TrySetResult();
                return new(call == 1 ? Wrong : Right, 4m);
            }

            await firstAnswered.Task;
            await Task.Delay(700);
            return new(Right, 0.5m);
        }, startTogether: 2);

        var (result, state) = await Run(Deploy(AtTheSameTime), provider);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([5m, 5m], Reserved(state, "one"));
        Assert.True(provider.Log.IndexOf("answered two 1") < provider.Log.IndexOf("asked one 2"), string.Join(", ", provider.Log));
        Assert.DoesNotContain(await Events(), item => item.Type == EventTypes.CommandRejected);
        Assert.Equal(8.5m, state.MoneyCommitted());
    }

    [Fact]
    public async Task ACallIsRefusedWhenNothingRunsAndLessIsLeftThanTheAgentsDearestCallCost()
    {
        var provider = new Provider((_, _) => Task.FromResult(new Reply(Wrong, 6m)));

        var (result, state) = await Run(Deploy(OneItem), provider);

        AssertRefused(result);
        Assert.Single(state.ModelCalls);
        Assert.Equal(["asked one 1", "answered one 1"], provider.Log);
    }

    [Fact]
    public async Task TheDearestCallIsTheAgentsOwnSoACheapAgentGoesOn()
    {
        // 2 USD is left after the first agent's call of 8 USD. The second agent has only made calls of 0.50 USD.
        var provider = new Provider((item, call) => Task.FromResult(new Reply(item == "two" && call < 3 ? Wrong : Right, item == "one" ? 8m : 0.5m)));

        var (result, state) = await Run(Deploy(OneAfterTheOther), provider);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([2m, 1.5m, 1m], Reserved(state, "two"));
    }

    [Fact]
    public async Task NoCallIsSentWhenTheMoneyIsGone()
    {
        var provider = new Provider((_, _) => Task.FromResult(new Reply(Right, 10m)));

        var (result, _) = await Run(Deploy(OneAfterTheOther), provider);

        AssertRefused(result);
        Assert.Equal(["asked one 1", "answered one 1"], provider.Log);
    }

    [Fact]
    public async Task ACallWithoutAReportedCostKeepsAllItReserved()
    {
        var provider = new Provider((_, _) => Task.FromResult(new Reply(Wrong, null)));

        var (result, state) = await Run(Deploy(OneItem), provider);

        AssertRefused(result);
        Assert.Equal(10m, state.MoneyCommitted());
    }

    /// <summary>The failed call keeps its reservation for a later run, but nobody is working on it, so waiting for it would never end.</summary>
    [Fact]
    public async Task ACallDoesNotWaitForAnItemThatHasStopped()
    {
        var firstAnswered = new TaskCompletionSource();
        var provider = new Provider(async (item, _) =>
        {
            if (item == "one")
            {
                firstAnswered.TrySetResult();
                return new(Wrong, 4m);
            }

            await firstAnswered.Task;
            await Task.Delay(300);
            throw new InferenceException("The provider answered 400.");
        }, startTogether: 2);

        var (result, state) = await Run(Deploy(AtTheSameTime), provider).WaitAsync(TimeSpan.FromSeconds(30));

        AssertRefused(result);
        Assert.Equal(9m, state.MoneyCommitted());
    }

    [Fact]
    public async Task AFallbackMayUseTheMoneyOfTheCallItReplaces()
    {
        var provider = new Provider((_, call) => call == 1
            ? throw new InferenceException("The provider answered 503.", isTransportFailure: true)
            : Task.FromResult(new Reply(Right, 0.1m)));

        var (result, state) = await Run(Deploy(OneItem), provider);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([10m, 10m], Reserved(state, "one"));
        Assert.Equal("backup", state.ModelCallOf("one")!.OfferingId);
        Assert.Equal(0.1m, state.MoneyCommitted());
    }

    /// <summary>A judge follows the same rule, and is compared with its own calls, not with those of the agent it judges.</summary>
    [Fact]
    public async Task AJudgeReservesWhatIsLeftAndIsRefusedOnItsOwnDearestCall()
    {
        var deployment = Deploy(OneItem + " accept Good()");
        var provider = new Provider((item, _) => Task.FromResult(item == "one"
            ? new Reply(Right, 0.5m)
            : new Reply("""{"score": 0.1, "confidence": 0.9, "rationale": "No."}""", 4m)));

        var (result, state) = await Run(deployment, provider);

        // Two judgements cost 8 USD. The third draft fits in the 1 USD that is left, and its judge does not.
        AssertRefused(result);
        Assert.Equal([5m, 5m, 1m], Reserved(state, "one"));
        Assert.Equal([5m, 5m], state.ModelCalls.Where(call => call.WorkItemName.Contains("#gate:", StringComparison.Ordinal)).Select(call => call.ReservedUsd));
        Assert.Equal(9.5m, state.MoneyCommitted());
    }

    /// <summary>The event looks at spent and reserved money when an item ends, as before.</summary>
    [Theory]
    [InlineData(0.5, 0)]
    [InlineData(4, 1)]
    public async Task TheThresholdEventStillFollowsSpentAndReservedMoney(double cost, int events)
    {
        var deployment = Deploy(OneItem, "warn at 80%");
        var provider = new Provider((_, call) => Task.FromResult(new Reply(call == 1 ? Wrong : Right, (decimal)cost)));

        var (result, _) = await Run(deployment, provider);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(events, (await Events()).Count(item => item.Type == EventTypes.BudgetThresholdReached));
    }

    /// <summary>The next host works out the same reservations from the journal alone, wherever the first one stopped.</summary>
    [Fact]
    public async Task AnotherHostReservesTheSameAmountsWhereverTheFirstOneStopped()
    {
        // The provider answers a call it already answered in the same way.
        static Provider Same() => new((item, call) => Task.FromResult(new Reply(call == 1 ? Wrong : Right, item == "one" ? 3m : 0.5m)), byTurn: true);
        var commits = 0;
        var (_, whole) = await Run(Deploy(OneAfterTheOther), Same(), stopsBefore: _ => ++commits < 0);
        Assert.Equal([5m, 5m], Reserved(whole, "one"));
        Assert.Equal([4m, 3.5m], Reserved(whole, "two"));

        for (var at = 1; at <= commits; at += StopsAtEvery)
        {
            Execution = new ExecutionId($"exec-stop-{at}");
            var seen = 0;
            await Assert.ThrowsAsync<HostStoppedException>(() => Run(Deploy(OneAfterTheOther), Same(), stopsBefore: _ => ++seen == at));

            var (result, state) = await Run(Deploy(OneAfterTheOther), Same());

            Assert.True(result.Completed, $"Stopped before commit {at}: {result.Failure}");
            Assert.Equal(Reserved(whole, "one"), Reserved(state, "one"));
            Assert.Equal(Reserved(whole, "two"), Reserved(state, "two"));
        }
    }

    /// <summary>A stopped host left both calls open. The next one resumes both, and the first to finish waits for the other's money.</summary>
    [Fact]
    public async Task ANewHostWaitsForACallThatItHasStillToResume()
    {
        static Provider Same(int delay) => new(async (item, call) =>
        {
            await Task.Delay(item == "two" ? delay : 0);
            return new(item == "one" && call == 1 ? Wrong : Right, item == "one" ? 4m : 0.5m);
        }, byTurn: true);
        await Assert.ThrowsAsync<HostStoppedException>(() => Run(Deploy(AtTheSameTime), Same(0), stopsBefore: request => request is CompleteModelCallCommit));
        Assert.Equal(10m, (await Reopen().FindExecutionAsync(Execution))!.MoneyCommitted());

        var (result, state) = await Run(Deploy(AtTheSameTime), Same(600));

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(8.5m, state.MoneyCommitted());
    }

    [Fact]
    public async Task TwoHostsAtTheSameTimeStayWithinTheOneLimit()
    {
        var deployment = Deploy(AtTheSameTime);
        Provider Same() => new(async (_, _) =>
        {
            await Task.Delay(20);
            return new(Wrong, 2m);
        });

        var runs = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => Run(deployment, Same())))).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.All(runs, run => Assert.False(run.Result.Completed));
        var state = (await Reopen().FindExecutionAsync(Execution))!;
        Assert.Equal(state.ModelCalls.Count, state.ModelCalls.Select(call => (call.WorkItemName, call.Turn)).Distinct().Count());
        Assert.InRange(state.MoneyCommitted(), 2m, 10m);
    }

    private const string Offerings = """
        {
          "version": "t",
          "offerings": {
            "pinned-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000, "fallbackChain": ["backup"] },
            "backup": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
            "judge": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
          }
        }
        """;

    private static string Source(string work, string warning) => $$"""
        module demo.money

        artifact Note { text: Text }
        capability Make(topic: Text) -> Note { effects none }
        capability Improve(note: Note) -> Note { effects none }
        agent First { role "Write." provides Make autonomy { allow call allow publish } }
        agent Second {
          role "Write."
          provides Make, Improve
          autonomy { allow call allow publish }
          profile fast { model { require tier >= standard } }
        }

        evaluator IsGood(note: Note) -> Score
          judged by model { rubric = "Score the note." model { require tier >= advanced } }
        contract Good() for Note {
          require IsGood(subject) >= 0.8
          remediate { revise max 5 fail }
        }

        application App {
          input topic: Text
          budget { money <= 10 USD {{warning}} }
          objective Answer achievement {
            {{work}}
          }
          {{(warning.Length == 0 ? "" : "on Budget.ThresholdReached { switch Second to profile fast }")}}
        }
        """;

    private static Deployment Deploy(string work, string warning = "")
    {
        var source = Source(work, warning);
        var setup = """{ "evaluators": {}, "calibration": { "IsGood": "IsGood" }, "version": "t", "offerings": """ + System.Text.Json.Nodes.JsonNode.Parse(Offerings)!["offerings"]!.ToJsonString() + "}";
        var quality = work.Contains("accept", StringComparison.Ordinal)
            ? QualitySetup.Parse(setup, _ => CalibrationFixture.Record(source, "IsGood", "judge").ToJson())
            : null;
        var compiled = Deployment.Compile(source, Tenant, Host, [], quality);
        Assert.True(compiled.Deployment is not null, compiled.Error + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private async Task<(LocalRunResult Result, ExecutionState State)> Run(Deployment deployment, Provider provider, Func<CommitRequest, bool>? stopsBefore = null)
    {
        var store = stopsBefore is null ? Reopen() : new StoppingStore(Reopen(), stopsBefore);
        var result = await new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), provider).RunPlanAsync(
            deployment.Tenant, deployment.Host, Execution, new CorrelationId("corr"),
            deployment.PlanWith("pinned-1", offerings: OfferingCatalog.Parse(Offerings)), "EU payments", reactions: deployment.Reactions);
        return (result, (await Reopen().FindExecutionAsync(Execution))!);
    }

    private async Task<IReadOnlyList<EventEnvelope>> Events() => await Reopen().ExecutionEventsAsync(Execution);

    private static decimal?[] Reserved(ExecutionState state, string item) =>
        state.ModelCalls.Where(call => call.WorkItemName == item).OrderBy(call => call.Turn).Select(call => call.ReservedUsd).ToArray();

    private static void AssertRefused(LocalRunResult result)
    {
        Assert.False(result.Completed);
        Assert.Equal((AdmissionStage.Budget, "money-exhausted"), (result.Rejection!.DecidingStage, result.Rejection.Rule));
    }

    private sealed record Reply(string Text, decimal? CostUsd);

    /// <summary>Answers by work item and by how often that item called, and keeps the order of requests and answers.</summary>
    /// <param name="startTogether">How many first calls must have been sent before any of them is answered.</param>
    /// <param name="byTurn">Counts the new tries in the conversation instead of the requests, so a host that resumes a call gets the same answer.</param>
    private sealed class Provider(Func<string, int, Task<Reply>> answer, int startTogether = 1, bool byTurn = false) : IInferenceGateway
    {
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _started = new();
        private int _first;

        public List<string> Log { get; } = [];

        public async Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            var reply = await Next(request.WorkItemName, 1);
            return new(request.OfferingId, reply.Text, reply.CostUsd);
        }

        public async Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
        {
            var reply = await Next(request.WorkItemName, 1 + request.Messages.Count(message => message.Role == "assistant"));
            return new(request.OfferingId, reply.Text, [], reply.CostUsd);
        }

        private async Task<Reply> Next(string item, int turn)
        {
            var call = _calls.AddOrUpdate(item, 1, (_, count) => count + 1);
            Note($"asked {item} {call}");
            if (call == 1 && Interlocked.Increment(ref _first) == startTogether)
            {
                _started.TrySetResult();
            }

            await _started.Task;
            var reply = await answer(item, byTurn ? turn : call);
            Note($"answered {item} {call}");
            return reply;
        }

        private void Note(string what)
        {
            lock (Log)
            {
                Log.Add(what);
            }
        }
    }
}
