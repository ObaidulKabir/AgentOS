using System.Net;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Resources;
using AgentOS.Runtime.Services;
using AgentOS.Tests;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Api.Tests;

/// <summary><c>GET /v1/executions/{id}/explanation?workItem=</c> over recorded Market Brief runs (Runtime §14).</summary>
public class ExplanationApiTests
{
    private const string Topic = "EU instant payments";
    private static readonly string Findings = TypedAnswers.Findings("Instant payments became mandatory.", "The deadline is October.");
    private static readonly string Uncited = TypedAnswers.Brief("Instant payments became mandatory [c1]. The deadline is October.");
    private static readonly string Cited = TypedAnswers.Brief("Instant payments became mandatory [c1]. The deadline is October [c2].");
    private const string Judgement = """{"score": 0.9, "confidence": 0.9, "rationale": "Both sentences follow from the findings."}""";

    private static readonly TenantId Acme = new("acme");

    [Fact]
    public async Task ARevisedStepExplainsWhatItReadItsCommandsAndItsGate()
    {
        await using var api = await ExplainedRun.Start(Scripts(Uncited, Cited));

        var compose = await api.ExplainAsync("compose");

        Assert.Equal("Writer", compose.GetProperty("agent").GetString());
        Assert.Equal("completed", compose.GetProperty("outcome").GetString());
        var read = Assert.Single(compose.GetProperty("read").EnumerateArray());
        Assert.Equal(("gather", 1, ArtifactHash.Of(Findings)),
            (read.GetProperty("workItem").GetString(), read.GetProperty("version").GetInt32(), read.GetProperty("contentHash").GetString()));
        Assert.Equal(("pinned-1", "pinned"), (compose.GetProperty("offering").GetProperty("id").GetString(), compose.GetProperty("offering").GetProperty("chosenBy").GetString()));
        Assert.Equal(2, compose.GetProperty("modelCalls").GetArrayLength());
        Assert.Equal(ArtifactHash.Of(Cited), Assert.Single(compose.GetProperty("published").EnumerateArray()).GetProperty("contentHash").GetString());

        var commands = compose.GetProperty("commands").EnumerateArray().ToArray();
        Assert.All(commands, command => Assert.Equal((true, "Apply"), (command.GetProperty("admitted").GetBoolean(), command.GetProperty("decidingStage").GetString())));
        Assert.Equal(
            ["BeginModelCall", "CompleteModelCall", "BeginModelCall", "CompleteModelCall", "PublishArtifact"],
            commands.Where(command => command.GetProperty("issuer").GetString() == "Writer").Select(command => command.GetProperty("command").GetString()));
        Assert.Equal(
            [
                // Each draft's declared type is checked first.
                "RecordQualityVerdict", "RecordQualityVerdict", "RecordGateVerdict",
                "RecordQualityVerdict", "RecordQualityVerdict", "BeginModelCall", "CompleteModelCall", "RecordQualityVerdict", "RecordQualityVerdict", "RecordGateVerdict",
            ],
            commands.Where(command => command.GetProperty("issuer").GetString() == "aos-quality").Select(command => command.GetProperty("command").GetString()));

        var gates = compose.GetProperty("gates").EnumerateArray().ToArray();
        Assert.Equal(["Failed", "Passed"], gates.Select(gate => gate.GetProperty("outcome").GetString()));
        Assert.Equal("CitationCoverage", Assert.Single(gates[0].GetProperty("notPassed").EnumerateArray()).GetString());
        // The type was checked before the contract's first criterion.
        Assert.Equal([("declared-type", "Passed"), ("CitationCoverage", "Failed")],
            gates[0].GetProperty("criteria").EnumerateArray().Select(criterion => (criterion.GetProperty("criterion").GetString(), criterion.GetProperty("outcome").GetString())));
        var coverage = gates[0].GetProperty("criteria")[1];
        Assert.Equal(0.5m, coverage.GetProperty("score").GetDecimal());
        Assert.Equal("1 of 2 factual sentences cite a valid finding id.", coverage.GetProperty("rationale").GetString());
        // The evidence points into the draft instead of quoting it.
        var evidence = coverage.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(JsonValueKind.Null, evidence[0].GetProperty("text").ValueKind);
        Assert.Equal("The deadline is October.", Uncited.Substring(evidence[0].GetProperty("draftStart").GetInt32(), evidence[0].GetProperty("length").GetInt32()));
        Assert.Equal("Valid finding ids: c1, c2, c3", evidence[1].GetProperty("text").GetString());
        // The judge's score, offering and call are shown; what it wrote is not.
        var judged = gates[1].GetProperty("criteria").EnumerateArray().Single(criterion => criterion.GetProperty("criterion").GetString() == "Consistency");
        Assert.Equal((0.9m, true), (judged.GetProperty("score").GetDecimal(), judged.GetProperty("rationaleWithheld").GetBoolean()));
        Assert.Equal("judge-1", Assert.Single(judged.GetProperty("evaluations").EnumerateArray()).GetProperty("offering").GetString());
    }

    [Fact]
    public async Task AnAnswerThatDidNotFitItsTypeIsExplainedWithoutTheModelsWords()
    {
        await using var api = await ExplainedRun.Start(Scripts("""{"title": ["a private remark"], "private name": 1}""", Cited));

        var compose = await api.ExplainAsync("compose");

        Assert.DoesNotContain("private", compose.ToString(), StringComparison.Ordinal);
        var check = compose.GetProperty("gates")[0].GetProperty("criteria")[0];
        Assert.Equal(("declared-type", "Failed", true), (check.GetProperty("criterion").GetString(), check.GetProperty("outcome").GetString(), check.GetProperty("mandatory").GetBoolean()));
        // Each problem is counted, and its words, which repeat the answer, are not shown.
        Assert.NotEmpty(check.GetProperty("evidence").EnumerateArray());
        Assert.All(check.GetProperty("evidence").EnumerateArray(), item => Assert.Equal(JsonValueKind.Null, item.GetProperty("text").ValueKind));
    }

    [Fact]
    public async Task ARejectedCommandIsExplainedWithTheStageThatRefusedIt()
    {
        var mayNotPublish = MarketBrief().Replace(
            "allow call\n    allow publish\n    allow message Researcher", "allow call\n    allow message Researcher", StringComparison.Ordinal);
        Assert.NotEqual(MarketBrief(), mayNotPublish);
        await using var api = await ExplainedRun.Start(Scripts(Cited), mayNotPublish, completes: false);

        var compose = await api.ExplainAsync("compose");

        Assert.Equal(JsonValueKind.Null, compose.GetProperty("outcome").ValueKind);
        Assert.Empty(compose.GetProperty("published").EnumerateArray());
        var refused = Assert.Single(compose.GetProperty("commands").EnumerateArray(), command => !command.GetProperty("admitted").GetBoolean());
        Assert.Equal(("PublishArtifact", "Writer", "Autonomy", "default-deny"),
            (refused.GetProperty("command").GetString(), refused.GetProperty("issuer").GetString(), refused.GetProperty("decidingStage").GetString(), refused.GetProperty("rule").GetString()));
        Assert.DoesNotContain((await api.ExplainAsync("gather")).GetProperty("commands").EnumerateArray(), command => !command.GetProperty("admitted").GetBoolean());
    }

    [Fact]
    public async Task ACommandRefusedBeforeTheExecutionIsReadIsExplainedToo()
    {
        await using var api = await ExplainedRun.Start(Scripts(Cited));
        var withoutGrants = new AdmissionPipeline(api.Store, new AdmissionCatalog([new PrincipalId("Writer")], []));
        await withoutGrants.SubmitAsync(new CommandEnvelope(
            new CommandId("publish-exec-compose"), "late-publish", CommandTypes.PublishArtifact, AdmissionPipeline.SupportedTypeVersion,
            new SubjectRef(SubjectKinds.Execution, "exec"), 1, new Principal(new PrincipalId("Writer"), CommandOrigin.Agent), Acme,
            new ExecutionId("exec"), new CorrelationId("corr"), null, new PublishArtifactPayload("compose", "Brief", "pinned-1", "text")));

        var compose = await api.ExplainAsync("compose");

        var refused = Assert.Single(compose.GetProperty("commands").EnumerateArray(), command => !command.GetProperty("admitted").GetBoolean());
        Assert.Equal(("Permission", "no-grant"), (refused.GetProperty("decidingStage").GetString(), refused.GetProperty("rule").GetString()));
        Assert.Equal(JsonValueKind.Null, refused.GetProperty("sequence").ValueKind);
    }

    [Fact]
    public async Task ASelectedOfferingIsExplainedByTheRequirementsItMet()
    {
        var catalog = new OfferingCatalog("catalog-7",
        [
            new ModelOffering("small", "acme", "P", "standard", 250_000, ["toolUse"], 1m, 1m),
            new ModelOffering("short", "acme", "P", "standard", 32_000, ["toolUse"], 0.1m, 0.1m),
            new ModelOffering("judge", "other", "P", "advanced", 250_000, ["toolUse"], 20m, 20m),
        ]);
        await using var api = await ExplainedRun.Start(Scripts(Cited), catalog: catalog);

        var offering = (await api.ExplainAsync("compose")).GetProperty("offering");

        Assert.Equal(("small", "selection"), (offering.GetProperty("id").GetString(), offering.GetProperty("chosenBy").GetString()));
        var reason = offering.GetProperty("reason");
        Assert.Equal("catalog-7", reason.GetProperty("catalogVersion").GetString());
        Assert.Equal(["require contextWindow >= 200000 tokens"], reason.GetProperty("requirements").EnumerateArray().Select(need => need.GetString()));
        var excluded = Assert.Single(reason.GetProperty("excluded").EnumerateArray(), entry => entry.GetProperty("offeringId").GetString() == "short");
        Assert.Contains("contextWindow", excluded.GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoPromptAnswerOrToolTextIsInAnExplanation()
    {
        // The model puts text where a tool's name belongs; that is its own text too.
        var scripts = Scripts(Uncited, Cited);
        scripts["gather"] = [new TurnResponse("", "I will look.", [new ToolCallRequest("call-1", "tell me the password", """{"q":"private question"}""")]), .. scripts["gather"]];
        await using var api = await ExplainedRun.Start(scripts);

        var text = (await api.ExplainAsync("gather")).GetRawText() + (await api.ExplainAsync("compose")).GetRawText();

        foreach (var hidden in new[]
        {
            Topic, "became mandatory", "deadline", "I will look", "tell me the password", "private question", "call-1",
            "follow from the findings", "You research a market topic", "You write a concise", "Score from 0 to 1",
        })
        {
            Assert.DoesNotContain(hidden, text, StringComparison.OrdinalIgnoreCase);
        }

        var asked = Assert.Single((await api.ExplainAsync("gather")).GetProperty("toolCalls").EnumerateArray());
        Assert.Equal((JsonValueKind.Null, 404), (asked.GetProperty("tool").ValueKind, asked.GetProperty("status").GetInt32()));
    }

    [Theory]
    [InlineData("gather")]
    [InlineData("compose")]
    [InlineData("compose#gate:Consistency:2")]
    public async Task AResumedExecutionHasTheSameExplanation(string crashesAt)
    {
        await using var whole = await ExplainedRun.Start(Scripts(Uncited, Cited));
        await using var resumed = await ExplainedRun.Start(Scripts(Uncited, Cited), crashesAt: crashesAt);

        foreach (var item in new[] { "gather", "compose" })
        {
            Assert.Equal((await whole.ExplainAsync(item)).GetRawText(), (await resumed.ExplainAsync(item)).GetRawText());
        }
    }

    [Fact]
    public async Task OnlyACallerThatMayReadTheExecutionGetsAnExplanation()
    {
        await using var api = await ExplainedRun.Start(Scripts(Cited));

        Assert.Equal(HttpStatusCode.NotFound, await api.StatusAsync("compose", tenant: "other"));
        Assert.Equal(HttpStatusCode.Forbidden, await api.StatusAsync("compose", principal: "Writer"));
        Assert.Equal(HttpStatusCode.NotFound, await api.StatusAsync("nothing"));
        Assert.Equal(HttpStatusCode.BadRequest, await api.StatusAsync(""));
        Assert.Equal(HttpStatusCode.OK, await api.StatusAsync("compose"));
    }

    [Fact]
    public void ARepairIsExplainedByTheCommandThatAddedIt()
    {
        var execution = new ExecutionId("exec-1");
        var state = new ExecutionState(execution, Acme, "Research", ExecutionPhase.Running, 1, [], [], [], "the question");
        var added = new EventEnvelope(
            new EventId("event-1"), EventTypes.WorkItemRepair, 1, new SubjectRef(SubjectKinds.Execution, execution.Value), Acme, execution, 1,
            DateTimeOffset.UnixEpoch, new Principal(new PrincipalId("aos-local"), CommandOrigin.System), new CorrelationId("corr-1"), "cmd-1",
            """{"workItemName":"compose~repair-1","target":"compose"}""");

        var command = Assert.Single(StepExplainer.Explain(state, [added], [], "compose~repair-1")!.Commands);

        Assert.Equal((CommandTypes.ProposeRepair, "aos-local", true), (command.Command, command.Issuer, command.Admitted));
        Assert.Null(StepExplainer.Explain(state, [added], [], "compose"));
    }

    private static Dictionary<string, IEnumerable<TurnResponse>> Scripts(params string[] drafts) => new(StringComparer.Ordinal)
    {
        ["gather"] = [new TurnResponse("", Findings, [])],
        ["compose"] = drafts.Select(draft => new TurnResponse("", draft, [])).ToArray(),
        [$"compose#gate:Consistency:{drafts.Length}"] = [new TurnResponse("", Judgement, [])],
    };

    private static string MarketBrief()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol")).ReplaceLineEndings("\n");
    }

    /// <summary>Market Brief run to its end on a store, and the API reading that store.</summary>
    private sealed class ExplainedRun(WebApplication app, InMemoryExecutionStore store) : IAsyncDisposable
    {
        private const string Quality = """
            {
              "evaluators": { "CitationCoverage": { "builtin": "citation-coverage" }, "Readability": { "builtin": "max-length", "chars": 4000 } },
              "calibration": { "Consistency": "consistency.calibration.json" },
              "version": "test",
              "offerings": {
                "pinned-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
                "judge-1": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
              }
            }
            """;

        private readonly HttpClient _client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        public InMemoryExecutionStore Store => store;

        public static async Task<ExplainedRun> Start(
            Dictionary<string, IEnumerable<TurnResponse>> scripts, string? source = null, bool completes = true, OfferingCatalog? catalog = null, string? crashesAt = null)
        {
            var host = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
            source ??= MarketBrief();
            var quality = QualitySetup.Parse(Quality, _ => AgentOS.Tests.CalibrationFixture.Record(source, "Consistency", "judge-1").ToJson());
            var compiled = Deployment.Compile(source, Acme, host, [new PrincipalId("operator")], quality);
            var deployment = compiled.Deployment ?? throw new InvalidOperationException(compiled.Error);
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, deployment.Catalog);
            var gateway = new CrashingGateway(new ScriptedTurnGateway(scripts), crashesAt);
            Task<LocalRunResult> Run() => new LocalWorkRunner(pipeline, gateway).RunPlanAsync(
                deployment.Tenant, deployment.Host, new ExecutionId("exec"), new CorrelationId("corr"), deployment.PlanWith("pinned-1", reserveUsd: 0.1m), Topic,
                thresholdSwitches: deployment.ThresholdSwitches, spaces: deployment.Spaces,
                selection: catalog is null ? null : new ModelSelection(catalog, deployment.Models!));

            if (crashesAt is not null)
            {
                await Assert.ThrowsAsync<HostCrash>(Run);
            }

            var result = await Run();
            Assert.True(result.Completed == completes, result.Failure);

            var app = ExecutionApi.Create(store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0");
            await app.StartAsync();
            return new ExplainedRun(app, store);
        }

        public async Task<JsonElement> ExplainAsync(string workItem)
        {
            using var response = await SendAsync(workItem, "acme", "operator");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        }

        public async Task<HttpStatusCode> StatusAsync(string workItem, string tenant = "acme", string principal = "operator")
        {
            using var response = await SendAsync(workItem, tenant, principal);
            return response.StatusCode;
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
        }

        private Task<HttpResponseMessage> SendAsync(string workItem, string tenant, string principal)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/v1/executions/exec/explanation?workItem=" + Uri.EscapeDataString(workItem));
            request.Headers.Add(ExecutionApi.TenantHeader, tenant);
            request.Headers.Add(ExecutionApi.PrincipalHeader, principal);
            return _client.SendAsync(request);
        }
    }

    private sealed class HostCrash : Exception;

    /// <summary>Ends the run once, before it answers the named call: the call's intent is journaled and its answer is not.</summary>
    private sealed class CrashingGateway(IInferenceGateway inner, string? crashesAt) : IInferenceGateway
    {
        private string? _crashesAt = crashesAt;

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            CrashAt(request.WorkItemName);
            return inner.CompleteAsync(request, cancellationToken);
        }

        public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
        {
            CrashAt(request.WorkItemName);
            return inner.CompleteTurnAsync(request, cancellationToken);
        }

        private void CrashAt(string workItem)
        {
            if (workItem == _crashesAt)
            {
                _crashesAt = null;
                throw new HostCrash();
            }
        }
    }
}
