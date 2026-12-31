using System.Net;
using System.Text;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// Runs of an agent with <c>allow spend &lt;= N USD per assignment</c> (ADR-0067) that needs more than one model call on a work item, with
/// scripted answers. Each store runs all of it.
/// </summary>
public abstract class AssignmentSpendScenarios
{
    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    private ExecutionId Execution { get; set; } = new("exec-agent-spend");

    /// <summary>The agent's limit is below, at and above the application's share for one call, and there may be no share at all.</summary>
    [Theory]
    [InlineData("2", "budget { money <= 10 USD }")]
    [InlineData("5", "budget { money <= 10 USD }")]
    [InlineData("9", "budget { money <= 10 USD }")]
    [InlineData("2", "")]
    public async Task ACheapCallLeavesRoomForTheCallAfterItsTool(string limit, string budget)
    {
        var script = Script([Search(0.00012m), Answer("Found two sources.", 0.00012m)]);

        var (result, state) = await Run(Deploy(limit, budget), script);

        Assert.True(result.Completed, result.Failure + " (" + result.Rejection?.Rule + ")");
        Assert.Equal(2, state.ModelCalls.Count(call => call.WorkItemName == "gather"));
    }

    /// <summary>A new try for an answer of the wrong shape (ADR-0065) is a call like the one after a tool.</summary>
    [Fact]
    public async Task ACheapCallLeavesRoomForANewTry()
    {
        var script = Script([Answer("No JSON.", 0.00012m), Answer("""{"text":"Two sources."}""", 0.00012m)]);

        var (result, state) = await Run(Deploy("2", "", result: "Findings"), script);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([2m, 1.99988m], Reserved(state));
    }

    [Fact]
    public async Task EachCallReservesTheUsualShareUntilLessIsLeft()
    {
        // The application's share for one call is 5 USD.
        var script = Script([Search(1m), Search(2m), Search(1m), Answer("Done.", 0.5m)]);

        var (result, state) = await Run(Deploy("6", TenDollars), script);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal([5m, 5m, 3m, 2m], Reserved(state));
        AssertNeverAbove(6m, state);
    }

    [Fact]
    public async Task ACallIsNotSentWhenLessIsLeftThanTheDearestOneCost()
    {
        var script = Script([Search(0.8m), Search(0.5m), Answer("Never asked for.", 0.8m)]);

        var (result, state) = await Run(Deploy("2", TenDollars), script);

        // 0.70 USD is left, which is more than the last call cost, but less than the first one did.
        AssertRefused(result);
        Assert.Equal([2m, 1.2m], Reserved(state));
        Assert.Equal(2, script.Requests.Count);
        Assert.Single(await Events(), item => item.Type == EventTypes.CommandRejected);
        AssertNeverAbove(2m, state);
    }

    [Fact]
    public async Task ACallIsSentWhenExactlyTheDearestCostIsLeftAndNoneIsWhenNothingIs()
    {
        var script = Script([Search(1m), Search(1m), Answer("Never asked for.", 0m)]);

        var (result, state) = await Run(Deploy("2", TenDollars), script);

        AssertRefused(result);
        Assert.Equal([2m, 1m], Reserved(state));
        Assert.Equal(2, script.Requests.Count);
        AssertNeverAbove(2m, state);
    }

    [Fact]
    public async Task ACallThatCostsMoreThanTheLimitIsRecordedAndIsTheLast()
    {
        var script = Script([Search(2.5m), Answer("Never asked for.", 0m)]);

        var (result, state) = await Run(Deploy("2", TenDollars), script);

        AssertRefused(result);
        Assert.Equal(2.5m, Assert.Single(state.ModelCalls).ActualUsd);
        Assert.Single(script.Requests);
    }

    [Fact]
    public async Task ACallWithoutAReportedCostKeepsAllItReserved()
    {
        var script = Script([Search(0.5m), Search(null), Answer("Never asked for.", 0m)]);

        var (result, state) = await Run(Deploy("2", TenDollars), script);

        AssertRefused(result);
        Assert.Equal([2m, 1.5m], Reserved(state));
        Assert.Equal(2, script.Requests.Count);
        AssertNeverAbove(2m, state);
    }

    /// <summary>The next host works out the same reservations from the journal alone, wherever the first one stopped.</summary>
    [Fact]
    public async Task AnotherHostReservesTheSameAmountsWhereverTheFirstOneStopped()
    {
        TurnResponse[] answers = [Search(0.3m), Search(0.2m), Answer("Done.", 0.1m)];
        var commits = 0;
        var (_, whole) = await Run(Deploy("2", TenDollars), Script(answers), stopsBefore: _ => ++commits < 0);
        Assert.Equal([2m, 1.7m, 1.5m], Reserved(whole));
        Assert.True(commits > 10, $"{commits} commits");

        for (var at = 1; at <= commits; at += StopsAtEvery)
        {
            Execution = new ExecutionId($"exec-stop-{at}");
            var seen = 0;
            await Assert.ThrowsAsync<HostStoppedException>(() => Run(Deploy("2", TenDollars), Script(answers), stopsBefore: _ => ++seen == at));

            // The provider answers a call it already answered in the same way, so the script goes on from the first call without a recorded answer.
            var answered = (await Reopen().FindExecutionAsync(Execution))?.ModelCalls.Count(call => call.WorkItemName == "gather" && call.Content is not null) ?? 0;
            var (result, state) = await Run(Deploy("2", TenDollars), Script(answers[answered..]));

            Assert.True(result.Completed, $"Stopped before commit {at}: {result.Failure}");
            Assert.Equal(Reserved(whole), Reserved(state));
            AssertNeverAbove(2m, state);
        }
    }

    /// <summary>Two hosts that run the same work item at the same time share one limit and add no call to it.</summary>
    [Fact]
    public async Task TwoHostsAtTheSameTimeStayWithinTheOneLimit()
    {
        TurnResponse[] answers = [Search(0.8m), Search(0.8m), Answer("Never asked for.", 0.8m)];
        var deployment = Deploy("2", TenDollars);

        var runs = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => Run(deployment, Script(answers)))));

        Assert.All(runs, run => Assert.False(run.Result.Completed));
        var state = (await Reopen().FindExecutionAsync(Execution))!;
        Assert.Equal(state.ModelCalls.Count, state.ModelCalls.Select(call => call.Turn).Distinct().Count());
        Assert.InRange(state.ModelCalls.Count, 1, 2);
        AssertNeverAbove(2m, state);
    }

    private const string TenDollars = "budget { money <= 10 USD }";

    /// <summary>How many commits lie between two of the points at which a host is stopped.</summary>
    protected virtual int StopsAtEvery => 1;

    private async Task<IReadOnlyList<EventEnvelope>> Events() => await Reopen().ExecutionEventsAsync(Execution);

    private static decimal?[] Reserved(ExecutionState state) =>
        state.ModelCalls.Where(call => call.WorkItemName == "gather").OrderBy(call => call.Turn).Select(call => call.ReservedUsd).ToArray();

    /// <summary>When each call was admitted, its reservation fitted under the limit with everything the calls before it count for.</summary>
    private static void AssertNeverAbove(decimal limit, ExecutionState state)
    {
        var spent = 0m;
        foreach (var call in state.ModelCalls.Where(call => call.WorkItemName == "gather").OrderBy(call => call.Turn))
        {
            Assert.True(spent + call.ReservedUsd <= limit, $"Turn {call.Turn} reserved {call.ReservedUsd} USD after {spent} USD.");
            spent += call.ActualUsd ?? call.ReservedUsd!.Value;
        }

        Assert.True(spent <= limit, $"{spent} USD counted.");
    }

    private static void AssertRefused(LocalRunResult result)
    {
        Assert.False(result.Completed);
        Assert.Equal((AdmissionStage.Budget, "assignment-spend-exhausted"), (result.Rejection!.DecidingStage, result.Rejection.Rule));
    }

    private static Deployment Deploy(string limit, string budget, string result = "Text")
    {
        var compiled = Deployment.Compile($$"""
            module demo.spend

            import std.tools.web.Search

            artifact Findings { text: Text }

            capability Gather(topic: Text) -> {{result}} { effects read.external }
            capability Write(findings: {{result}}) -> Text { effects none }
            agent Researcher {
              role "Search, then answer."
              provides Gather
              uses Search
              autonomy { allow call allow publish allow tools allow spend <= {{limit}} USD per assignment }
            }
            agent Writer { role "Write." provides Write autonomy { allow call allow publish } }

            application App {
              input topic: Text
              {{budget}}
              objective Answer achievement {
                work gather = Gather(topic) by Researcher
                work write = Write(gather.output) by Writer
              }
            }
            """, Tenant, Host, []);
        Assert.True(compiled.Deployment is not null, compiled.Error + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private async Task<(LocalRunResult Result, ExecutionState State)> Run(
        Deployment deployment, IInferenceGateway gateway, Func<CommitRequest, bool>? stopsBefore = null)
    {
        var tools = ToolFiles.ParseTools(
            """{"tools":{"Search":{"description":"Searches.","effect":"read.external","method":"GET","baseUrl":"https://tools.example.test/v1","path":"/search"}}}""",
            _ => null, new HttpClient(new SearchEndpoint()));
        var store = stopsBefore is null ? Reopen() : new StoppingStore(Reopen(), stopsBefore);
        var result = await new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway, tools: tools).RunPlanAsync(
            deployment.Tenant, deployment.Host, Execution, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "EU payments");
        return (result, (await Reopen().FindExecutionAsync(Execution))!);
    }

    private static ScriptedTurnGateway Script(TurnResponse[] gather) => new(new Dictionary<string, IEnumerable<TurnResponse>>
    {
        ["gather"] = gather,
        ["write"] = [Answer("A brief.", 0.00012m)],
    });

    private static TurnResponse Search(decimal? costUsd) =>
        new(string.Empty, null, [new ToolCallRequest("search-" + Guid.NewGuid().ToString("N"), "Search", """{"q":"EU payments"}""")], costUsd);

    private static TurnResponse Answer(string text, decimal? costUsd) => new(string.Empty, text, [], costUsd);

    private sealed class SearchEndpoint : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"hits":2}""", Encoding.UTF8, "application/json") });
    }

    private sealed class HostStoppedException : Exception;

    /// <summary>The host is gone just before one of its commits.</summary>
    private sealed class StoppingStore(IExecutionStore inner, Func<CommitRequest, bool> stopsBefore) : IExecutionStore
    {
        public Task<long> GetEpochAsync(CancellationToken cancellationToken = default) => inner.GetEpochAsync(cancellationToken);

        public Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) => inner.FindExecutionAsync(id, cancellationToken);

        public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.FindIdempotencyAsync(tenant, idempotencyKey, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            inner.ExecutionEventsAsync(id, afterSequence, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
            inner.TenantRejectionsAsync(tenant, cancellationToken);

        public Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default) =>
            stopsBefore(request) ? throw new HostStoppedException() : inner.CommitAsync(expectedEpoch, request, cancellationToken);
    }
}
