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
    [Fact]
    public async Task MarketBriefRunsAgainstARealHttpProviderWithTheKeyFromTheEnvironment()
    {
        using var provider = LocalProvider.Start();
        var keyVariable = "AOS_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyVariable, "sk-local-test");
        var connections = Connections(provider.BaseUrl, keyVariable);
        // The gate runs for real: built-ins bound, Consistency calibrated, and a judge of another family (ADR-0044).
        var quality = Path.Combine(Path.GetTempPath(), $"aos-cli-test-quality-{Guid.NewGuid():N}.json");
        File.WriteAllText(quality, """
            {
              "evaluators": {
                "CitationCoverage": { "builtin": "citation-coverage" },
                "Readability": { "builtin": "max-length", "chars": 4000 }
              },
              "calibration": { "Consistency": { "agreementLowerBound": 0.9 } },
              "version": "test",
              "offerings": {
                "brief": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
                "judge": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
              }
            }
            """);
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, stdout, stderr) = await Run(
                ["run", "--local", MarketBriefPath(), "--offering", "brief", "--input", "EU payments", "--providers", connections, "--quality", quality, "--execution", "via-provider"], store);

            Assert.True(exitCode == 0, stderr);
            Assert.Equal(2, stdout.Split("answer from local-model").Length - 1);
            Assert.Contains("event 21 Execution.Completed", stdout);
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
                ["brief"] = new { apiBaseUrl = baseUrl, modelId = "local-model", apiKeyEnv = keyVariable },
                ["judge"] = new { apiBaseUrl = baseUrl, modelId = "judge-model", apiKeyEnv = keyVariable },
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

        private LocalProvider(int port)
        {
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

        public static LocalProvider Start()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new LocalProvider(port);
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

                // The judge model answers as an evaluator; any other model writes a cited answer.
                var content = model == "judge-model"
                    ? """{"score": 0.9, "confidence": 0.9, "rationale": "Supported."}"""
                    : "answer from " + model + " [c1].";
                var answer = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { role = "assistant", content } } },
                }));
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(answer);
                context.Response.Close();
            }
        }
    }
}
