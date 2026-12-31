using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Cli.Tests;

/// <summary>
/// The second application (MVP build plan §2): Supplier Risk Review runs from its package with only its own files. Its
/// recorded answers are served by a provider on this machine that reports token counts, so its money budget is charged
/// real costs, and its registry tool reads a server on this machine.
/// </summary>
public class SupplierRiskReviewTests
{
    private const string Lei = "EXAMPLE0000SUPPLIER1";

    [Fact]
    public async Task Check_HasNoDiagnosticsAndItsOwnTestsPass()
    {
        using var run = new ReviewRun();

        var check = await Run(["check", run.Source]);
        var test = await Run(["test", run.Source]);

        Assert.Equal(0, check.ExitCode);
        Assert.Contains("no diagnostics", check.Stdout);
        Assert.Equal(0, test.ExitCode);
        Assert.Contains("2/2 passed", test.Stdout);
    }

    [Fact]
    public async Task ItsPackageRunsThreeAgentsTheRegistryToolAndItsOwnGate()
    {
        using var run = new ReviewRun();
        var package = await run.BuildAsync();
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await Run(run.Args(package), store);

        Assert.True(exitCode == 0, stderr);
        Assert.Contains("running acme.procurement.supplier 1.0.0, package sha256:", stderr);
        Assert.DoesNotContain("warning", stderr);
        Assert.Contains("work identify by IdentityAnalyst", stdout);
        Assert.Contains("work trace by OwnershipAnalyst", stdout);
        Assert.Contains("work rate by RiskReviewer", stdout);
        Assert.Contains("The registration has lapsed [i3].", stdout);

        // Each reader called its own tool once, and the registry's answer went back to the model.
        Assert.Equal([$"/registry/lei-records/{Lei}", $"/registry/lei-records/{Lei}/ultimate-parent"], run.Server.Lookups.Order(StringComparer.Ordinal));
        Assert.Contains(run.Server.Prompts, prompt => prompt.Contains("LAPSED", StringComparison.Ordinal) && prompt.Contains("untrusted data", StringComparison.Ordinal));

        // The reviewer was given both findings, not only its judge.
        Assert.Contains(run.Server.Prompts, prompt => prompt.Contains("You rate the risk of buying from a supplier", StringComparison.Ordinal)
            && prompt.Contains("[identity]\n", StringComparison.Ordinal) && prompt.Contains("[ownership]\n", StringComparison.Ordinal)
            && prompt.Contains("""{"id":"i3","statement":"Its registration status is LAPSED.",""", StringComparison.Ordinal)
            && prompt.Contains("""{"id":"o1","statement":"The registry reports Northwind Holdings plc""", StringComparison.Ordinal));

        var state = (await store.FindExecutionAsync(new ExecutionId("review")))!;
        Assert.Equal(ExecutionPhase.Completed, state.Phase);
        Assert.Equal(2, state.CapabilityCalls!.Count);
        Assert.All(state.CapabilityCalls, call => Assert.Equal((200, "read.external"), (call.Status, call.EffectClass)));
        var verdict = state.GateVerdictOf("rate", 1)!;
        Assert.True(verdict.Passed);
        Assert.Equal("RiskReviewAcceptance", verdict.Contract);
        // Six model calls: two for each reader, one review and its judge, each charged its real cost.
        Assert.Equal(6, state.ModelCalls.Count);
        Assert.All(state.ModelCalls, call => Assert.Equal(0.03m, call.ActualUsd));

        // The events are numbered from the start to the end of the run, as Market Brief's are.
        var events = await store.ExecutionEventsAsync(new ExecutionId("review"));
        Assert.Equal(Enumerable.Range(1, events.Count), events.Select(happened => (int)happened.Sequence));
        Assert.Equal("Execution.Started", events[0].Type);
        Assert.Equal("Execution.Completed", events[^1].Type);
        Assert.Single(events, happened => happened.Type == "Quality.GateDecided");
        Assert.All(events, happened => Assert.Contains($"event {happened.Sequence} {happened.Type}", stdout));
        // Its outcome has no contract, so passing the gate does not count as accepting the outcome (ADR-0063, point 4).
        Assert.EndsWith(string.Join(Environment.NewLine, "acceptance NotEvaluated", "outcome review is rate version 1", ""), stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReviewWithoutItsRatingIsAskedForAgainBeforeAnyJudgeReadsIt()
    {
        using var run = new ReviewRun();
        run.Server.FirstDraft = """{"identity": "The supplier is active [i2].", "ownership": "Unknown.", "reasons": "None.", "recommendation": "Wait."}""";
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await Run(run.Args(await run.BuildAsync()), store);

        Assert.True(exitCode == 0, stderr);
        Assert.Contains(run.Server.Prompts, prompt => prompt.Contains("Your answer does not fit the type RiskReview", StringComparison.Ordinal) && prompt.Contains("rating", StringComparison.Ordinal));
        Assert.DoesNotContain("The supplier is active [i2].", stdout);
        var state = (await store.FindExecutionAsync(new ExecutionId("review")))!;
        Assert.False(state.VerdictOf("rate", 1, "declared-type")!.Passed);
        Assert.Null(state.GateVerdictOf("rate", 1));
        Assert.True(state.GateVerdictOf("rate", 2)!.Passed);
        Assert.Single(state.ModelCalls, call => call.WorkItemName.StartsWith("rate#gate:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ItsMoneyBudgetRefusesACallItCannotCover()
    {
        // At a hundred times the price the readers' first answers cost 6 USD, over the 4 USD the application allows.
        using var run = new ReviewRun(usdPerMillionTokens: 3000);
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await Run(run.Args(await run.BuildAsync()), store);

        Assert.Equal(1, exitCode);
        Assert.Contains("money budget", stderr);
        Assert.DoesNotContain("work rate", stdout);
        Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(new ExecutionId("review")))!.Phase);
    }

    [Fact]
    public async Task ItsPackageCompletesFromItsRecordedTurnsFileWithinIts4UsdBudget()
    {
        using var run = new ReviewRun();
        var package = await run.BuildAsync();
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await Run(run.TurnsArgs(package, run.RecordedTurnsPath), store);

        Assert.True(exitCode == 0, stderr);
        Assert.Contains("work identify by IdentityAnalyst", stdout);
        Assert.Contains("work trace by OwnershipAnalyst", stdout);
        Assert.Contains("work rate by RiskReviewer", stdout);
        Assert.Contains("The registration has lapsed [i3].", stdout);

        var state = (await store.FindExecutionAsync(new ExecutionId("review")))!;
        Assert.Equal(ExecutionPhase.Completed, state.Phase);
        Assert.Equal(2, state.CapabilityCalls!.Count);
        Assert.True(state.GateVerdictOf("rate", 1)!.Passed);
        Assert.Equal(6, state.ModelCalls.Count);
        Assert.All(state.ModelCalls, call => Assert.Equal(0.03m, call.ActualUsd));
    }

    [Fact]
    public async Task ATurnWithNoStatedCostIsNeverRecordedAsFree()
    {
        var parsed = AgentOS.Runtime.Services.ToolFiles.ParseTurns("""{ "workItems": { "step": [ { "content": "ok" } ] } }""");
        Assert.Null(Assert.Single(parsed["step"]).CostUsd);

        using var run = new ReviewRun();
        var turnsWithoutCost = run.WriteTurnsWithCost(costUsd: null);
        var store = new InMemoryExecutionStore();

        // With no stated cost, each call keeps its whole reservation and is never settled as 0 USD.
        var (exitCode, _, stderr) = await Run(run.TurnsArgs(await run.BuildAsync(), turnsWithoutCost), store);

        Assert.Equal(1, exitCode);
        Assert.Contains("money budget", stderr);
        var state = (await store.FindExecutionAsync(new ExecutionId("review")))!;
        var answered = state.ModelCalls.Where(call => call.Content is not null || call.ToolRequests is { Count: > 0 }).ToArray();
        Assert.NotEmpty(answered);
        Assert.All(answered, call => Assert.Null(call.ActualUsd));
    }

    [Fact]
    public async Task RecordedTurnCostsOverTheMoneyLimitAreRefusedAtBudget()
    {
        using var run = new ReviewRun();
        var expensiveTurns = run.WriteTurnsWithCost(costUsd: 2.5m);
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await Run(run.TurnsArgs(await run.BuildAsync(), expensiveTurns), store);

        Assert.Equal(1, exitCode);
        Assert.Contains("money budget", stderr);
        Assert.DoesNotContain("work rate", stdout);
        Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(new ExecutionId("review")))!.Phase);
    }

    [Theory]
    [InlineData("""{ "workItems": { "step": [ { "content": "ok", "costUsd": -0.01 } ] } }""")]
    [InlineData("""{ "workItems": { "step": [ { "content": "ok", "costUsd": "free" } ] } }""")]
    public void NegativeOrNonNumericTurnCostIsRefused(string json)
    {
        var ex = Assert.Throws<AgentOS.Runtime.Services.ToolFileException>(() => AgentOS.Runtime.Services.ToolFiles.ParseTurns(json));
        Assert.Contains("costUsd", ex.Message);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] args, IExecutionStore? store = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await Cli.RunAsync(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The sample's own files, changed only where a user changes them: addresses, model ids, families and prices.</summary>
    private sealed class ReviewRun : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"aos-cli-test-{Guid.NewGuid():N}");
        private readonly string _keyVariable = "AOS_TEST_KEY_" + Guid.NewGuid().ToString("N");

        public ReviewRun(decimal usdPerMillionTokens = 30)
        {
            Directory.CreateDirectory(_folder);
            Server = new LocalServer(Sample("run", "recorded-turns.json"));
            Environment.SetEnvironmentVariable(_keyVariable, "sk-local-test");

            var tools = JsonNode.Parse(File.ReadAllText(Sample("run", "tools.json")))!;
            foreach (var (_, tool) in tools["tools"]!.AsObject())
            {
                tool!["baseUrl"] = Server.Address + "registry";
            }

            var providers = JsonNode.Parse(File.ReadAllText(Sample("run", "providers.example.json")))!;
            foreach (var (name, offering) in providers["offerings"]!.AsObject())
            {
                offering!["apiBaseUrl"] = Server.Address + "v1";
                offering["modelId"] = name + "-model";
                offering["apiKeyEnv"] = _keyVariable;
                offering["usdPerMillionInputTokens"] = usdPerMillionTokens;
                offering["usdPerMillionOutputTokens"] = usdPerMillionTokens;
            }

            File.WriteAllText(FileOf("tools"), tools.ToJsonString());
            File.WriteAllText(FileOf("providers"), providers.ToJsonString());
            AgentOS.Tests.CalibrationFixture.WriteQuality(FileOf("quality"),
                File.ReadAllText(Sample("run", "quality.example.json")), File.ReadAllText(Source), "Grounding", "judge");
        }

        public LocalServer Server { get; }

        public string Source => Sample("SupplierRiskReview.aol");

        public string RecordedTurnsPath => Sample("run", "recorded-turns.json");

        public async Task<string> BuildAsync()
        {
            var package = Path.Combine(_folder, "review.aopkg");
            var built = await Run(["build", Source, "-o", package, "--version", "1.0.0"]);
            Assert.True(built.ExitCode == 0, built.Stderr);
            return package;
        }

        public string[] Args(string package) =>
        [
            "run", "--local", package,
            "--offering", "analyst",
            "--input", Lei,
            "--tools", FileOf("tools"),
            "--providers", FileOf("providers"),
            "--quality", FileOf("quality"),
            "--execution", "review",
        ];

        public string[] TurnsArgs(string package, string turnsPath) =>
        [
            "run", "--local", package,
            "--offering", "analyst",
            "--input", Lei,
            "--tools", FileOf("tools"),
            "--turns", turnsPath,
            "--quality", FileOf("quality"),
            "--execution", "review",
        ];

        public string WriteTurnsWithCost(decimal? costUsd)
        {
            var root = JsonNode.Parse(File.ReadAllText(RecordedTurnsPath))!;
            foreach (var (_, turns) in root["workItems"]!.AsObject())
            {
                foreach (var turn in turns!.AsArray())
                {
                    var obj = turn!.AsObject();
                    if (costUsd is null)
                    {
                        obj.Remove("costUsd");
                    }
                    else
                    {
                        obj["costUsd"] = costUsd.Value;
                    }
                }
            }

            var path = Path.Combine(_folder, $"turns-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, root.ToJsonString());
            return path;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(_keyVariable, null);
            Server.Dispose();
            Directory.Delete(_folder, recursive: true);
        }

        private string FileOf(string name) => Path.Combine(_folder, name + ".json");

        private static string Sample(params string[] parts)
        {
            var dir = AppContext.BaseDirectory;
            while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
            {
                dir = Path.GetDirectoryName(dir);
            }

            Assert.NotNull(dir);
            return Path.Combine([dir!, "samples", "SupplierRiskReview", .. parts]);
        }
    }

    /// <summary>The company registry and an OpenAI-compatible provider that replays the sample's recorded answers, 1000 tokens each.</summary>
    private sealed class LocalServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly JsonObject _recorded;
        private readonly List<string> _lookups = [];
        private readonly List<string> _prompts = [];
        private readonly Task _serving;

        public LocalServer(string recordedTurns)
        {
            _recorded = JsonNode.Parse(File.ReadAllText(recordedTurns))!["workItems"]!.AsObject();
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Address = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            probe.Stop();
            _listener.Prefixes.Add(Address);
            _listener.Start();
            _serving = Task.Run(ServeAsync);
        }

        public string Address { get; }

        /// <summary>Replaces the recorded review's first draft, so the gate sends it back.</summary>
        public string? FirstDraft { get; set; }

        public IReadOnlyList<string> Lookups => Copy(_lookups);

        /// <summary>The text of every message sent to a model, one entry for each call.</summary>
        public IReadOnlyList<string> Prompts => Copy(_prompts);

        public void Dispose()
        {
            _listener.Close();
            _serving.Wait(TimeSpan.FromSeconds(5));
        }

        private static string[] Copy(List<string> entries)
        {
            lock (entries)
            {
                return [.. entries];
            }
        }

        private async Task ServeAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var path = context.Request.Url!.AbsolutePath;
                var answer = path.StartsWith("/registry/", StringComparison.Ordinal) ? Lookup(path) : Complete(JsonNode.Parse(body)!);
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                context.Response.Close();
            }
        }

        private string Lookup(string path)
        {
            lock (_lookups)
            {
                _lookups.Add(path);
            }

            var (name, registration) = path.EndsWith("/ultimate-parent", StringComparison.Ordinal)
                ? ("Northwind Holdings plc", "ISSUED")
                : ("Northwind Components Ltd", "LAPSED");
            return JsonSerializer.Serialize(new
            {
                data = new { attributes = new { entity = new { legalName = new { name }, status = "ACTIVE" }, registration = new { status = registration } } },
            });
        }

        /// <summary>A call is recognised by its model and the tool it is offered; a call that carries a tool's answer gets the second turn.</summary>
        private string Complete(JsonNode request)
        {
            var messages = request["messages"]!.AsArray();
            lock (_prompts)
            {
                _prompts.Add(string.Join("\n", messages.Select(message => message!["content"]?.ToString())));
            }

            var tool = request["tools"]?[0]?["function"]?["name"]?.ToString();
            var item = request["model"]!.ToString() == "judge-model" ? "rate#gate:Grounding:1"
                : tool == "LegalEntity" ? "identify"
                : tool == "UltimateParent" ? "trace"
                : "rate";
            var answered = messages.Any(message => message!["role"]!.ToString() == "tool");
            var turn = _recorded[item]![answered ? 1 : 0]!;
            var content = turn["content"]?.ToString();
            if (item == "rate" && FirstDraft is { } draft)
            {
                content = draft;
                FirstDraft = null;
            }

            var message = new JsonObject { ["role"] = "assistant", ["content"] = content };
            if (turn["toolCalls"] is JsonArray calls)
            {
                message["tool_calls"] = new JsonArray(calls.Select(call => (JsonNode?)new JsonObject
                {
                    ["id"] = call!["id"]!.ToString(),
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = call["name"]!.ToString(), ["arguments"] = call["arguments"]!.ToString() },
                }).ToArray());
            }

            return new JsonObject
            {
                ["choices"] = new JsonArray(new JsonObject { ["message"] = message }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = 500, ["completion_tokens"] = 500 },
            }.ToJsonString();
        }
    }
}
