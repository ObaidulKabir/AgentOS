using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using AgentOS.Tests;

namespace AgentOS.Runtime.Services.Tests;

public class ToolFilesTests
{
    private const string Tools = """
        {"tools":{"Search":{"description":"Searches the index.","effect":"read.external","method":"GET",
          "baseUrl":"https://search.example.test/v1","path":"/search","apiKeyEnv":"SEARCH_KEY",
          "parameters":{"type":"object","properties":{"q":{"type":"string"}}}}}}
        """;

    private static readonly string Found = TypedAnswers.Findings("Two sources report the rules.");
    private static readonly string Written = TypedAnswers.Brief("EU payments are regulated [c1].");

    private static readonly string Turns = $$"""
        {"workItems":{
          "gather":[
            {"toolCalls":[{"id":"call-1","name":"Search","arguments":"{\"q\":\"EU payments\"}"}]},
            {"content":{{JsonSerializer.Serialize(Found)}} }],
          "compose":[{"content":{{JsonSerializer.Serialize(Written)}} }] } }
        """;

    [Fact]
    public void AToolsFileBuildsRoutesAndTakesTheKeyFromTheEnvironment()
    {
        var catalog = ToolFiles.ParseTools(Tools, name => name == "SEARCH_KEY" ? "search-secret" : null);

        var route = catalog.Routes["Search"];
        Assert.Equal("read.external", route.EffectClass);
        Assert.Equal("Searches the index.", route.Definition.Description);
        Assert.Equal("object", route.Definition.Parameters["type"]!.GetValue<string>());
    }

    [Fact]
    public void AToolWhoseKeyIsNotSetIsRefusedWithTheVariableName()
    {
        var problem = Assert.Throws<ToolFileException>(() => ToolFiles.ParseTools(Tools, _ => null));

        Assert.Contains("SEARCH_KEY", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AToolWithAnUnknownEffectIsRefused()
    {
        var bad = Tools.Replace("read.external", "wide.open", StringComparison.Ordinal);

        var problem = Assert.Throws<ToolFileException>(() => ToolFiles.ParseTools(bad, _ => "k"));

        Assert.Contains("wide.open", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AToolMaySetHowMuchOfAnAnswerIsKept()
    {
        var longer = Tools.Replace("\"method\"", "\"maxAnswerChars\":16000,\"method\"", StringComparison.Ordinal);

        Assert.Equal(16000, ToolFiles.ParseTools(longer, _ => "k").Routes["Search"].MaxAnswerChars);
        Assert.Equal(StandardLoop.MaxToolAnswerChars, ToolFiles.ParseTools(Tools, _ => "k").Routes["Search"].MaxAnswerChars);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("100001")]
    [InlineData("\"16000\"")]
    [InlineData("null")]
    public void AnAnswerLimitThatIsNotAUsableNumberIsRefused(string limit)
    {
        var bad = Tools.Replace("\"method\"", "\"maxAnswerChars\":" + limit + ",\"method\"", StringComparison.Ordinal);

        var problem = Assert.Throws<ToolFileException>(() => ToolFiles.ParseTools(bad, _ => "k"));

        Assert.Contains("maxAnswerChars", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMarketBriefSearchToolNeedsNoKeyAndOnlyReads()
    {
        var file = Path.Combine(Path.GetDirectoryName(MarketBriefPath())!, "smoke", "tools.json");

        var route = Assert.Single(ToolFiles.ParseTools(File.ReadAllText(file), _ => null).Routes);

        Assert.Equal("Search", route.Key);
        Assert.Equal("read.external", route.Value.EffectClass);
        Assert.Equal(16000, route.Value.MaxAnswerChars);
    }

    [Fact]
    public void AnMcpToolParsesFromTheToolsFileWithItsEffectAndServerName()
    {
        const string mcp = """{"tools":{"Index":{"effect":"read.external","mcp":{"endpoint":"https://mcp.example.test/mcp","tool":"search_index"}}}}""";

        var catalog = ToolFiles.ParseTools(mcp, _ => null);

        Assert.Equal("read.external", catalog.Routes["Index"].EffectClass);
    }

    [Fact]
    public void AnMcpServerOnAnInsecureAddressIsRefused()
    {
        const string mcp = """{"tools":{"Index":{"effect":"read.external","mcp":{"endpoint":"http://mcp.example.test/mcp"}}}}""";

        var problem = Assert.Throws<ToolFileException>(() => ToolFiles.ParseTools(mcp, _ => null));

        Assert.Contains("https", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATurnsFileScriptsEachWorkItemInOrder()
    {
        var scripts = ToolFiles.ParseTurns(Turns);

        Assert.Equal(["gather", "compose"], scripts.Keys.ToArray());
        var gather = scripts["gather"].ToArray();
        Assert.Equal("Search", Assert.Single(gather[0].ToolCalls).Name);
        Assert.Equal(Found, gather[1].Content);
    }

    [Fact]
    public void ATurnWithNeitherTextNorToolCallsIsRefused()
    {
        var problem = Assert.Throws<ToolFileException>(() => ToolFiles.ParseTurns("""{"workItems":{"gather":[{}]}}"""));

        Assert.Contains("gather", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MarketBriefRunsItsSearchToolThroughTheRunnerFromFiles()
    {
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var compiled = Deployment.Compile(File.ReadAllText(MarketBriefPath()), new TenantId("local"), host, callers: [], MarketBriefQuality.Setup);
        Assert.Null(compiled.Error);
        var deployment = compiled.Deployment!;
        var searches = new CountingSearch();
        var catalog = ToolFiles.ParseTools(Tools, _ => "search-secret", new HttpClient(searches));
        // The gate's model evaluation answers from the same script, under its own journal name.
        var scripts = ToolFiles.ParseTurns(Turns).ToDictionary(script => script.Key, script => script.Value, StringComparer.Ordinal);
        scripts["compose#gate:Consistency:1"] = [new TurnResponse(string.Empty, MarketBriefQuality.JudgeAnswer, [])];
        var gateway = new ScriptedTurnGateway(scripts);
        var store = new InMemoryExecutionStore();

        var grants = new AdmissionCatalog(
            [deployment.Host.Id, new PrincipalId("Researcher"), new PrincipalId("Writer"), Deployment.QualityEngine.Id],
            [
                new Grant(deployment.Tenant, Deployment.QualityEngine.Id, AdmissionActions.QualityVerdict),
                new Grant(deployment.Tenant, Deployment.QualityEngine.Id, AdmissionActions.ModelCall),
                .. new[] { AdmissionActions.StartExecution, AdmissionActions.RecordStep, AdmissionActions.CompleteExecution }
                    .Select(action => new Grant(deployment.Tenant, deployment.Host.Id, action)),
                new Grant(deployment.Tenant, new PrincipalId("Researcher"), AdmissionActions.ModelCall),
                new Grant(deployment.Tenant, new PrincipalId("Researcher"), AdmissionActions.PublishArtifact),
                new Grant(deployment.Tenant, new PrincipalId("Researcher"), AdmissionActions.CapabilityInvoke),
                new Grant(deployment.Tenant, new PrincipalId("Writer"), AdmissionActions.ModelCall),
                new Grant(deployment.Tenant, new PrincipalId("Writer"), AdmissionActions.PublishArtifact),
            ],
            [
                new AutonomyConstraint(new PrincipalId("Researcher"), AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(new PrincipalId("Researcher"), AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
                new AutonomyConstraint(new PrincipalId("Researcher"), AdmissionActions.CapabilityInvoke, AutonomyVerdict.Allow),
                new AutonomyConstraint(new PrincipalId("Writer"), AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(new PrincipalId("Writer"), AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            ]);

        var result = await new LocalWorkRunner(new AdmissionPipeline(store, grants), gateway, tools: catalog).RunPlanAsync(
            deployment.Tenant, deployment.Host, new ExecutionId("exec-market-brief-tools"), new CorrelationId("corr"),
            deployment.PlanWith("pinned-1"), "EU payments");

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(1, searches.Calls);
        Assert.Equal(Written, result.State!.Artifacts.Single(a => a.WorkItemName == "compose").Content);
        var call = Assert.Single(result.State.CapabilityCalls!);
        Assert.Equal("Search", call.Capability);
        Assert.Equal(200, call.Status);
        // The brief read the findings as the version and hash that were published, so the journal can show what it read.
        var gathered = result.State.Artifacts.Single(artifact => artifact.WorkItemName == "gather");
        Assert.Equal(new ArtifactReference("gather", 1, ArtifactHash.Of(gathered.Content)), Assert.Single(result.State.ModelCallOf("compose")!.Inputs!));
        // The Researcher was offered the Search tool, and only that one.
        var offered = gateway.Requests.First(request => request.WorkItemName == "gather");
        Assert.Equal(["Search"], offered.Tools.Select(tool => tool.Name).ToArray());
    }

    [Theory]
    [InlineData("""{"command":"npx","args":["-y","files-server"]}""")]
    [InlineData("""{"transport":"stdio","command":"files-server"}""")]
    public void AStdioMcpServerIsRefusedWhenTheFileLoads(string server)
    {
        var file = """{"tools":{"Files":{"effect":"read.internal","mcp":""" + server + "}}}";

        var refused = Assert.Throws<ToolFileException>(() => ToolFiles.ParseTools(file, _ => null));

        Assert.Contains("tool 'Files' names a stdio MCP server", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ADR-0040", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnMcpToolWithoutAnEndpointNamesTheDecision()
    {
        var refused = Assert.Throws<ToolFileException>(() =>
            ToolFiles.ParseTools("""{"tools":{"Files":{"effect":"read.internal","mcp":{"tool":"read"}}}}""", _ => null));

        Assert.Contains("needs \"mcp.endpoint\"", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ADR-0040", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyTheToolsTheFileNamesAreOfferedFromAnMcpServer()
    {
        // The model's tool list is built from the file. The server is never asked what it lists, so a tool it lists but the
        // file does not name cannot reach the model.
        var server = new CountingSearch();
        var tools = ToolFiles.ParseTools(
            """{"tools":{"Lookup":{"description":"Looks a term up.","effect":"read.external","mcp":{"endpoint":"https://mcp.example.test/mcp","tool":"lookup"}}}}""",
            _ => null,
            new HttpClient(server));
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["compose"] = [new TurnResponse(string.Empty, "A brief that needed no lookup.", [])],
        });
        var researcher = new PrincipalId("Researcher");
        var runtime = new Principal(new PrincipalId("runtime"), CommandOrigin.System);
        var tenant = new TenantId("acme");
        var catalog = new AdmissionCatalog(
            [runtime.Id, researcher],
            [
                new Grant(tenant, runtime.Id, AdmissionActions.StartExecution),
                new Grant(tenant, runtime.Id, AdmissionActions.RecordStep),
                new Grant(tenant, researcher, AdmissionActions.ModelCall),
                new Grant(tenant, researcher, AdmissionActions.PublishArtifact),
            ],
            [
                new AutonomyConstraint(researcher, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
                new AutonomyConstraint(researcher, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            ]);
        var loop = new StandardLoop(new AdmissionPipeline(new InMemoryExecutionStore(), catalog), gateway, tools: tools);
        var step = new WorkStep("MarketBrief", "compose", researcher.Value, "Write a brief.", "EU payments", "Brief", "pinned-1", Tools: ["Lookup"]);

        var result = await loop.RunAsync(tenant, runtime, new ExecutionId("exec-mcp-offer"), new CorrelationId("corr"), step);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["Lookup"], Assert.Single(gateway.Requests).Tools.Select(tool => tool.Name).ToArray());
        Assert.Equal(0, server.Calls);
    }

    private static string MarketBriefPath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "samples")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol");
    }

    /// <summary>A fake search endpoint that answers every call and counts them.</summary>
    private sealed class CountingSearch : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"hits":2}""", Encoding.UTF8, "application/json"),
            });
        }
    }
}
