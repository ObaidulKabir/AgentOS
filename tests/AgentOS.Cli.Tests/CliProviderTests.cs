using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Cli.Tests;

/// <summary><c>aos run --local --providers</c>: model calls go over HTTP to an OpenAI-compatible provider.</summary>
public class CliProviderTests
{
    private const string Quality = """
        {
          "evaluators": {
            "CitationCoverage": { "builtin": "citation-coverage" },
            "Readability": { "builtin": "max-length", "chars": 4000 }
          },
          "version": "test",
          "offerings": {
            "brief": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
            "judge": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
          }
        }
        """;

    [Fact]
    public async Task MarketBriefRunsAgainstARealHttpProviderWithTheKeyFromTheEnvironment()
    {
        using var provider = LocalProvider.Start();
        var keyVariable = "AOS_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyVariable, "sk-local-test");
        var connections = Connections(provider.BaseUrl, keyVariable);
        // The gate runs for real: built-ins bound, Consistency calibrated, and a judge of another family (ADR-0044).
        var quality = Path.Combine(Path.GetTempPath(), $"aos-cli-test-quality-{Guid.NewGuid():N}.json");
        var calibration = AgentOS.Tests.CalibrationFixture.WriteQuality(quality, Quality, File.ReadAllText(MarketBriefPath()), "Consistency", "judge");
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, stdout, stderr) = await Run(
                ["run", "--local", MarketBriefPath(), "--offering", "brief", "--input", "EU payments", "--providers", connections, "--quality", quality, "--execution", "via-provider"], store);

            Assert.True(exitCode == 0, stderr);
            Assert.Equal(2, stdout.Split("answer from local-model").Length - 1);
            Assert.Contains("event 24 Execution.Completed", stdout);
            Assert.Equal(ExecutionPhase.Completed, (await store.FindExecutionAsync(new ExecutionId("via-provider")))!.Phase);
            // Two producer calls, and the gate's judge on its own offering and model.
            Assert.Equal(3, provider.Requests.Count);
            Assert.All(provider.Requests, request => Assert.Equal("Bearer sk-local-test", request.Authorization));
            Assert.Equal(2, provider.Requests.Count(request => request.Model == "local-model"));
            Assert.Single(provider.Requests, request => request.Model == "judge-model");
            Assert.Contains(provider.Requests, request => request.UserMessage == "EU payments");
            Assert.DoesNotContain("sk-local-test", stdout + stderr);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVariable, null);
            File.Delete(connections);
            File.Delete(quality);
            File.Delete(calibration);
        }
    }

    [Fact]
    public async Task AFailedRunShowsItsFinishedWorkItsFailureAndItsCost()
    {
        // The provider answers the research and then refuses the brief, as one does when its credit runs out.
        using var provider = LocalProvider.Start(answers: 1, reportUsage: true);

        var (exitCode, stdout, stderr) = await RunMarketBrief(provider);

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("event 1 Execution.", stderr);
        // As text a person can read, not as the JSON that was published.
        Assert.Contains("aos: work 'gather' finished:" + Environment.NewLine + "# topic\nEU payments", stderr);
        Assert.Contains("answer from local-model [c1].", stderr);
        Assert.DoesNotContain("\"claims\"", stderr);
        Assert.Contains("aos: work 'compose' did not finish", stderr);
        Assert.Contains("its last model call failed 1 time: Offering 'brief' failed: the provider answered 402: Out of credits.", stderr);
        Assert.Contains("aos: cost so far: 0.006 USD for 1 answered model call; 1 failed attempt not included", stderr);
        Assert.StartsWith("aos: run failed", stderr.TrimEnd().Split(Environment.NewLine)[^1]);
        Assert.DoesNotContain("sk-local-test", stderr);
    }

    [Fact]
    public async Task ARunThatFailsItsGateShowsTheLastDraftAndWhyItWasRefused()
    {
        using var provider = LocalProvider.Start(judgeScore: 0.1, reportUsage: true);

        var (exitCode, _, stderr) = await RunMarketBrief(provider);

        Assert.Equal(1, exitCode);
        Assert.Contains("aos: work 'compose' did not finish", stderr);
        Assert.Contains("aos: quality check 'Consistency': Failed", stderr);
        Assert.Contains("aos: last draft of 'compose', not published:", stderr);
        Assert.Contains("answer from local-model [c1].", stderr[stderr.IndexOf("aos: last draft", StringComparison.Ordinal)..]);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunMarketBrief(LocalProvider provider)
    {
        var keyVariable = "AOS_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyVariable, "sk-local-test");
        var connections = Connections(provider.BaseUrl, keyVariable);
        var quality = Path.Combine(Path.GetTempPath(), $"aos-cli-test-quality-{Guid.NewGuid():N}.json");
        var calibration = AgentOS.Tests.CalibrationFixture.WriteQuality(quality, Quality, File.ReadAllText(MarketBriefPath()), "Consistency", "judge");
        try
        {
            return await Run(
                ["run", "--local", MarketBriefPath(), "--offering", "brief", "--input", "EU payments", "--providers", connections, "--quality", quality],
                new InMemoryExecutionStore());
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVariable, null);
            File.Delete(connections);
            File.Delete(quality);
            File.Delete(calibration);
        }
    }

    [Fact]
    public async Task AMissingKeyStopsTheRunBeforeItStarts()
    {
        var connections = Connections("https://openrouter.ai/api/v1", "AOS_TEST_KEY_NEVER_SET_" + Guid.NewGuid().ToString("N"));
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, _, stderr) = await Run(
                ["run", "--local", MarketBriefPath(), "--offering", "brief", "--input", "x", "--providers", connections, "--execution", "never"], store);

            Assert.Equal(2, exitCode);
            Assert.Contains("needs the environment variable AOS_TEST_KEY_NEVER_SET_", stderr);
            Assert.Null(await store.FindExecutionAsync(new ExecutionId("never")));
        }
        finally
        {
            File.Delete(connections);
        }
    }

    [Fact]
    public async Task AnOfferingTheFileDoesNotNameStopsTheRunBeforeItStarts()
    {
        var keyVariable = "AOS_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyVariable, "sk-x");
        var connections = Connections("https://openrouter.ai/api/v1", keyVariable);
        try
        {
            var (exitCode, _, stderr) = await Run(
                ["run", "--local", MarketBriefPath(), "--offering", "other", "--input", "x", "--providers", connections], new InMemoryExecutionStore());

            Assert.Equal(2, exitCode);
            Assert.Contains("has no connection for offering 'other'", stderr);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVariable, null);
            File.Delete(connections);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunTakesExactlyOneOfRecordingOrProviders(bool both)
    {
        string[] model = both ? ["--recording", "a.txt", "--providers", "b.json"] : [];

        var (exitCode, _, stderr) = await Run(["run", "--local", MarketBriefPath(), "--offering", "brief", "--input", "x", .. model], new InMemoryExecutionStore());

        Assert.Equal(2, exitCode);
        Assert.Contains("exactly one of --recording, --turns or --providers", stderr);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] args, IExecutionStore store)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await Cli.RunAsync(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string Connections(string baseUrl, string keyVariable)
    {
        var path = Path.Combine(Path.GetTempPath(), $"aos-providers-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            offerings = new Dictionary<string, object>
            {
                ["brief"] = new { apiBaseUrl = baseUrl, modelId = "local-model", apiKeyEnv = keyVariable, usdPerMillionInputTokens = 2, usdPerMillionOutputTokens = 10 },
                ["judge"] = new { apiBaseUrl = baseUrl, modelId = "judge-model", apiKeyEnv = keyVariable, usdPerMillionInputTokens = 2, usdPerMillionOutputTokens = 10 },
            },
        }));
        return path;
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

    private sealed record ReceivedRequest(string? Authorization, string? Model, string? UserMessage);

    /// <summary>An OpenAI-compatible Chat Completions endpoint on this machine that answers "answer from {model}".</summary>
    private sealed class LocalProvider : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly List<ReceivedRequest> _requests = [];
        private readonly Task _serving;
        private readonly int _answers;
        private readonly double _judgeScore;
        private readonly bool _reportUsage;

        private LocalProvider(int port, int answers, double judgeScore, bool reportUsage)
        {
            _answers = answers;
            _judgeScore = judgeScore;
            _reportUsage = reportUsage;
            BaseUrl = $"http://localhost:{port}/v1";
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            _serving = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }

        public IReadOnlyList<ReceivedRequest> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        /// <summary>Answers the first <paramref name="answers"/> requests and refuses the rest with 402.</summary>
        public static LocalProvider Start(int answers = int.MaxValue, double judgeScore = 0.9, bool reportUsage = false)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new LocalProvider(port, answers, judgeScore, reportUsage);
        }

        public void Dispose()
        {
            _listener.Close();
            try
            {
                _serving.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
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
                using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
                var model = body.RootElement.GetProperty("model").GetString();
                var user = body.RootElement.GetProperty("messages").EnumerateArray()
                    .First(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString();
                lock (_requests)
                {
                    _requests.Add(new ReceivedRequest(context.Request.Headers["Authorization"], model, user));
                }

                if (Requests.Count > _answers)
                {
                    context.Response.StatusCode = 402;
                    await context.Response.OutputStream.WriteAsync("""{"error":{"message":"Out of credits"}}"""u8.ToArray());
                    context.Response.Close();
                    continue;
                }

                // The judge model answers as an evaluator; any other model writes a cited answer.
                var content = model == "judge-model"
                    ? JsonSerializer.Serialize(new { score = _judgeScore, confidence = 0.9, rationale = "Judged." })
                    : AgentOS.Tests.TypedAnswers.Both("answer from " + model + " [c1].");
                var answer = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { role = "assistant", content } } },
                    usage = _reportUsage ? new { prompt_tokens = 500, completion_tokens = 500 } : null,
                }));
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(answer);
                context.Response.Close();
            }
        }
    }
}
