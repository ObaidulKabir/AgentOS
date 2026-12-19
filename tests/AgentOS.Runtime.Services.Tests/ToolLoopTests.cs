using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Tools;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services.Tests;

public class ToolLoopTests
{
    private static readonly TenantId Tenant = new("acme");
    private static readonly Principal Runtime = new(new PrincipalId("runtime"), CommandOrigin.System);
    private static readonly PrincipalId Researcher = new("Researcher");
    private static readonly ExecutionId Execution = new("exec-tools");

    [Fact]
    public async Task AModelCanAskForAToolAndAnswerWithItsResult()
    {
        var tools = new Tools(HttpStatusCode.OK, """{"hits":2}""");
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] =
            [
                Ask("call-1", "Search", """{"q":"EU payments"}"""),
                Text("A brief on EU payments."),
            ],
        });

        var (result, store) = await RunAsync(gateway, tools, ["Search"]);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal("A brief on EU payments.", result.Inference!.Content);
        var artifact = Assert.Single(result.State!.Artifacts);
        Assert.Equal("A brief on EU payments.", artifact.Content);
        var call = Assert.Single(result.State.CapabilityCalls!);
        Assert.Equal("Search", call.Capability);
        Assert.Equal(200, call.Status);
        Assert.Equal(1, tools.Calls);
        var events = await store.ExecutionEventsAsync(Execution);
        Assert.Contains(events, e => e.Type == EventTypes.CapabilityInvocationRecorded);
        Assert.Contains(events, e => e.Type == EventTypes.CapabilityInvocationCompleted);

        // The second turn was told the answer, marked as external data.
        var answer = Assert.Single(gateway.Requests[1].Messages, m => m.Role == "tool");
        Assert.Equal("call-1", answer.ToolCallId);
        Assert.Contains("untrusted data; HTTP 200", answer.Content, StringComparison.Ordinal);
        Assert.Contains("hits", answer.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AToolErrorGoesBackToTheModelRatherThanFailingTheStep()
    {
        var tools = new Tools(HttpStatusCode.TooManyRequests, "slow down");
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] = [Ask("call-1", "Search", """{"q":"x"}"""), Text("Written without the search.")],
        });

        var (result, _) = await RunAsync(gateway, tools, ["Search"]);

        Assert.True(result.Completed, result.Failure);
        var answer = Assert.Single(gateway.Requests[1].Messages, m => m.Role == "tool");
        Assert.Contains("HTTP 429", answer.Content, StringComparison.Ordinal);
        Assert.Equal(429, Assert.Single(result.State!.CapabilityCalls!).Status);
    }

    [Theory]
    [InlineData(null, 4000)]
    [InlineData(6000, 6000)]
    public async Task ALongAnswerIsCutAtTheToolsOwnLimitInTheJournalAndForTheModel(int? limit, int kept)
    {
        var tools = new Tools(HttpStatusCode.OK, new string('a', 7000));
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] = [Ask("call-1", "Search", """{"q":"x"}"""), Text("Done.")],
        });

        var (result, _) = await RunAsync(gateway, tools, ["Search"], limit);

        Assert.True(result.Completed, result.Failure);
        var expected = new string('a', kept) + "…";
        Assert.Equal(expected, Assert.Single(result.State!.CapabilityCalls!).Body);
        Assert.EndsWith("\n" + expected, Assert.Single(gateway.Requests[1].Messages, m => m.Role == "tool").Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALoopStopsAfterFiveToolRounds()
    {
        var tools = new Tools(HttpStatusCode.OK, "{}");
        var turns = Enumerable.Range(1, MaxRounds + 1).Select(i => Ask("call-" + i, "Search", """{"q":"again"}""")).ToArray();
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>> { ["compose"] = turns });

        var (result, _) = await RunAsync(gateway, tools, ["Search"]);

        Assert.False(result.Completed);
        Assert.Contains("more than 5 times", result.Failure, StringComparison.Ordinal);
        Assert.Equal(MaxRounds, tools.Calls);
        Assert.Equal(MaxRounds, result.State!.CapabilityCalls!.Count);
    }

    [Fact]
    public async Task AWriteWhoseAnswerIsLostIsHeldAndNotSentAgain()
    {
        var tools = new Tools(HttpStatusCode.OK, "", noAnswer: true);
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] = [Ask("call-1", "Publish", """{"title":"EU payments"}""")],
        });

        var (result, _) = await RunAsync(gateway, tools, ["Publish"]);

        Assert.False(result.Completed);
        Assert.Contains("held for review", result.Failure, StringComparison.Ordinal);
        Assert.Equal(1, tools.Calls);
        var held = Assert.Single(result.State!.CapabilityCalls!);
        Assert.Equal("write.external", held.EffectClass);
        Assert.Null(held.Status);
    }

    [Fact]
    public async Task AToolTheStepDoesNotOfferIsAnsweredWithoutBeingSent()
    {
        var tools = new Tools(HttpStatusCode.OK, "{}");
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] = [Ask("call-1", "Email", """{"to":"someone"}"""), Text("Written without email.")],
        });

        var (result, _) = await RunAsync(gateway, tools, ["Search"]);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(0, tools.Calls);
        var refused = Assert.Single(result.State!.CapabilityCalls!, c => c.Capability == "Email");
        Assert.Equal(404, refused.Status);
    }

    private const int MaxRounds = StandardLoop.MaxToolRounds;

    private static TurnResponse Ask(string id, string name, string arguments) =>
        new("pinned-1", null, [new ToolCallRequest(id, name, arguments)]);

    private static TurnResponse Text(string text) => new("pinned-1", text, []);

    private static async Task<(LocalRunResult Result, InMemoryExecutionStore Store)> RunAsync(
        ScriptedTurnGateway gateway, Tools tools, string[] offered, int? searchLimit = null)
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Runtime.Id, Researcher],
            [
                new Grant(Tenant, Runtime.Id, AdmissionActions.StartExecution),
                new Grant(Tenant, Runtime.Id, AdmissionActions.RecordStep),
                new Grant(Tenant, Researcher, AdmissionActions.ModelCall),
                new Grant(Tenant, Researcher, AdmissionActions.PublishArtifact),
                new Grant(Tenant, Researcher, AdmissionActions.CapabilityInvoke),
            ],
            [
                new AutonomyConstraint(Researcher, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(Researcher, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
                new AutonomyConstraint(Researcher, AdmissionActions.CapabilityInvoke, AutonomyVerdict.Allow),
            ]);
        var pipeline = new AdmissionPipeline(store, catalog);
        var routes = new Dictionary<string, ToolRoute>(StringComparer.Ordinal)
        {
            ["Search"] = new(new ToolDefinition("Search", "Searches the index.", JsonNode.Parse("""{"type":"object"}""")!), "read.external",
                searchLimit ?? StandardLoop.MaxToolAnswerChars),
            ["Publish"] = new(new ToolDefinition("Publish", "Publishes a brief.", JsonNode.Parse("""{"type":"object"}""")!), "write.external"),
        };
        var loop = new StandardLoop(pipeline, gateway, tools: new ToolCatalog(routes, tools.Gateway));
        var step = new WorkStep("MarketBrief", "compose", Researcher.Value, "Write a brief.", "EU payments", "Brief", "pinned-1",
            Tools: offered);

        var result = await loop.RunAsync(Tenant, Runtime, Execution, new CorrelationId("corr"), step);
        return (result, store);
    }

    /// <summary>A fake tool endpoint: one answer for every call, or no answer at all, counting its calls.</summary>
    private sealed class Tools(HttpStatusCode status, string body, bool noAnswer = false) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public IToolGateway Gateway => new HttpToolGateway(
            new Dictionary<string, HttpToolBinding>(StringComparer.Ordinal)
            {
                ["Search"] = new("Search", "read.external", "GET", new Uri("https://tools.example.test/v1"), "/search"),
                ["Publish"] = new("Publish", "write.external", "POST", new Uri("https://tools.example.test/v1"), "/briefs"),
            },
            new HttpClient(this));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (noAnswer)
            {
                throw new HttpRequestException("connection reset");
            }

            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
