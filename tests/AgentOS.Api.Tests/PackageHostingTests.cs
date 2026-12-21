using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Compiler.Packaging;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using AgentOS.Runtime.Services;

namespace AgentOS.Api.Tests;

/// <summary>The API hosts a checked package and records on each execution which package it ran (ADR-0045).</summary>
public sealed class PackageHostingTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("aos-host"), CommandOrigin.System);
    private static readonly PrincipalId Operator = new("operator");

    private readonly string _folder = Directory.CreateTempSubdirectory("aos-package-hosting-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task APackageIsHostedFromItsCsmAndEachExecutionRecordsItsIdentityAndVersion()
    {
        var built = Build(Summarize("You summarize the input."), "1.2.0");
        var path = Write("summarize.aopkg", built.Bytes);

        var hosted = await HostedSource.OpenAsync(path, Acme, Host, [Operator]);

        Assert.Null(hosted.Refusal);
        Assert.Equal(new PackageRef(built.Identity, "1.2.0"), hosted.Package);

        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        var store = new InMemoryExecutionStore();
        await using var api = await Api.Start(store, hosted, gateway);
        var started = await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        await api.UntilEndedAsync("exec-1");

        var execution = await api.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1", Json);
        Assert.Equal("Completed", execution.GetProperty("phase").GetString());
        Assert.Equal(built.Identity, execution.GetProperty("package").GetProperty("identity").GetString());
        Assert.Equal("1.2.0", execution.GetProperty("package").GetProperty("version").GetString());
        Assert.Equal(new PackageRef(built.Identity, "1.2.0"), (await store.FindExecutionAsync(new ExecutionId("exec-1")))!.Package);

        var events = await api.Client.GetStringAsync("/v1/executions/exec-1/events");
        Assert.Contains(built.Identity, events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExecutionHostedFromSourceRecordsNoPackage()
    {
        var path = Write("summarize.aol", Encoding.UTF8.GetBytes(Summarize("You summarize the input.")));

        var hosted = await HostedSource.OpenAsync(path, Acme, Host, [Operator]);
        Assert.Null(hosted.Package);

        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        await using var api = await Api.Start(new InMemoryExecutionStore(), hosted, gateway);
        await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json);
        await api.UntilEndedAsync("exec-1");

        var execution = await api.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1", Json);
        Assert.Equal(JsonValueKind.Null, execution.GetProperty("package").ValueKind);
    }

    [Fact]
    public async Task AnAlteredPackageIsRefusedBeforeAnythingIsDeployedAndTheMessageNamesTheEntry()
    {
        var bytes = Build(Summarize("You summarize the input."), "1.2.0").Bytes;
        var at = IndexOf(bytes, Encoding.UTF8.GetBytes("Summarizer"));
        bytes[at] = (byte)'s';
        var path = Write("altered.aopkg", bytes);

        var hosted = await HostedSource.OpenAsync(path, Acme, Host, [Operator]);

        Assert.Null(hosted.Compilation);
        Assert.Null(hosted.Package);
        Assert.NotNull(hosted.Refusal);
        Assert.Contains("entry '", hosted.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunningExecutionIsNotResumedByAHostRunningAnotherPackageOrSource()
    {
        var first = Build(Summarize("You summarize the input."), "1.0.0");
        var second = Build(Summarize("You summarize the input briefly."), "1.1.0");
        Assert.NotEqual(first.Identity, second.Identity);
        var store = new InMemoryExecutionStore();

        // The host running the first package was stopped after the start was committed and before any step ran.
        var original = await HostedSource.OpenAsync(Write("first.aopkg", first.Bytes), Acme, Host, [Operator]);
        var start = await new AdmissionPipeline(store, original.Compilation!.Deployment!.Catalog).SubmitAsync(StartCommand(original.Package));
        Assert.True(start.Accepted);

        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        foreach (var other in new[]
        {
            await HostedSource.OpenAsync(Write("second.aopkg", second.Bytes), Acme, Host, [Operator]),
            await HostedSource.OpenAsync(Write("summarize.aol", Encoding.UTF8.GetBytes(Summarize("You summarize the input."))), Acme, Host, [Operator]),
        })
        {
            await using var api = await Api.Start(store, other, gateway);
            var resumed = await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json);

            Assert.Equal(HttpStatusCode.Conflict, resumed.StatusCode);
            var problem = await resumed.Content.ReadAsStringAsync();
            Assert.Contains(first.Identity, problem, StringComparison.Ordinal);
            Assert.Contains("not resumed", problem, StringComparison.Ordinal);
        }

        Assert.Equal(0, gateway.CallCount);
        var untouched = (await store.FindExecutionAsync(new ExecutionId("exec-1")))!;
        Assert.Equal(ExecutionPhase.Running, untouched.Phase);
        Assert.Empty(untouched.Artifacts);

        // The host running the same package again resumes it.
        await using (var same = await Api.Start(store, original, gateway))
        {
            var resumed = await same.Client.PostAsJsonAsync("/v1/executions", Body(), Json);
            Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
            await same.UntilEndedAsync("exec-1");
        }

        Assert.Equal(ExecutionPhase.Completed, (await store.FindExecutionAsync(new ExecutionId("exec-1")))!.Phase);
        Assert.Equal(1, gateway.CallCount);
    }

    [Fact]
    public async Task AFinishedExecutionIsStillReadAfterTheHostMovesToAnotherPackage()
    {
        var first = Build(Summarize("You summarize the input."), "1.0.0");
        var second = Build(Summarize("You summarize the input briefly."), "1.1.0");
        var store = new InMemoryExecutionStore();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });

        await using (var before = await Api.Start(store, await HostedSource.OpenAsync(Write("first.aopkg", first.Bytes), Acme, Host, [Operator]), gateway))
        {
            await before.Client.PostAsJsonAsync("/v1/executions", Body(), Json);
            await before.UntilEndedAsync("exec-1");
        }

        await using var after = await Api.Start(store, await HostedSource.OpenAsync(Write("second.aopkg", second.Bytes), Acme, Host, [Operator]), gateway);
        var replayed = await after.Client.PostAsJsonAsync("/v1/executions", Body(), Json);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        var execution = await after.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1", Json);
        Assert.Equal(first.Identity, execution.GetProperty("package").GetProperty("identity").GetString());
    }

    [Theory]
    [InlineData("sha256:abc")]
    [InlineData("md5:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("sha256:ABCDEF0000000000000000000000000000000000000000000000000000000000")]
    public async Task AStartNamingAMalformedPackageIsRefusedAtAdmission(string identity)
    {
        var deployment = Deployment.Compile(Summarize("You summarize the input."), Acme, Host, [Operator]).Deployment!;
        var result = await new AdmissionPipeline(new InMemoryExecutionStore(), deployment.Catalog)
            .SubmitAsync(StartCommand(new PackageRef(identity, "1.0.0")));

        Assert.False(result.Accepted);
        Assert.Equal("package", result.Rule);
    }

    private static string Summarize(string role) => $$"""
        module demo.summarize

        capability Summarize(text: Text) -> Text { effects none }

        agent Summarizer {
          role "{{role}}"
          provides Summarize
          autonomy {
            allow call
            allow publish
          }
        }

        application SummarizeOnce {
          input text: Text
          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
          }
        }
        """;

    private static BuiltPackage Build(string source, string version)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors);
        return ApplicationPackage.Build(module, Lowering.Lower(module, checker.Binder), source, version);
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        }

        throw new InvalidOperationException("not found");
    }

    private static StartExecutionRequest Body() => new("start:exec-1", "exec-1", "SummarizeOnce", "corr-1", "cmd-1", "hello world");

    private static CommandEnvelope StartCommand(PackageRef? package) => new(
        new CommandId("cmd-1"),
        "start:exec-1",
        CommandTypes.StartExecution,
        AdmissionPipeline.SupportedTypeVersion,
        new SubjectRef(SubjectKinds.Execution, "exec-1"),
        ExpectedRevision: null,
        new Principal(Operator, CommandOrigin.Human),
        Acme,
        new ExecutionId("exec-1"),
        new CorrelationId("corr-1"),
        CausationId: null,
        new StartExecutionPayload("SummarizeOnce", "hello world", package));

    private sealed class Api(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public static async Task<Api> Start(IExecutionStore store, HostedSource hosted, IInferenceGateway gateway)
        {
            var deployment = hosted.Compilation?.Deployment ?? throw new InvalidOperationException(hosted.Compilation?.Error ?? hosted.Refusal);
            var app = ExecutionApi.Create(
                store, new AdmissionPipeline(store, deployment.Catalog), ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
                application: new HostedApplication(deployment, gateway, "pinned-1", Package: hosted.Package));
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Acme.Value);
            client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, Operator.Value);
            return new Api(app, client);
        }

        /// <summary>Reads the event stream until the server closes it, which it does after the execution ends.</summary>
        public async Task UntilEndedAsync(string executionId)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await Client.GetAsync(
                $"/v1/executions/{executionId}/events/stream", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            _ = await response.Content.ReadAsStringAsync(timeout.Token);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
