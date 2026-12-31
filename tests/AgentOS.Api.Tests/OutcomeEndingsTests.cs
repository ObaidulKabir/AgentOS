using System.Net.Http.Json;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Api.Tests;

/// <summary>
/// However an execution ends, its last event, the REST API and the command line name the same acceptance and the same version of the
/// outcome (ADR-0063, point 4). The three read one store: <c>aos run</c> writes it and the API serves it.
/// </summary>
public class OutcomeEndingsTests
{
    private const string Id = "exec-ending";
    private const string Contract = " accept MatchesTheChanges(changes)";

    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly PrincipalId Reader = new("operator");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static TheoryData<string, string, string, int?> Endings => new()
    {
        { "completed", "Completed", "Accepted", 1 },
        { "completed without a contract", "Completed", "NotEvaluated", 1 },
        { "failed", "Failed", "Rejected", 1 },
        { "cancelled", "Cancelled", "NotEvaluated", null },
        { "deadline passed", "Failed", "NotEvaluated", null },
        { "budget used up", "Failed", "NotEvaluated", null },
    };

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task TheEventTheApiAndTheCommandLineShowTheSameAcceptance(string ending, string phase, string acceptance, int? version)
    {
        using var folder = new Folder();
        var sample = File.ReadAllText(SamplePath("ReleaseNotes.aol"));
        var source = ending switch
        {
            "completed without a contract" => sample.Replace(Contract, "", StringComparison.Ordinal),
            "deadline passed" => sample.Replace("modelCalls <= 4", "wallTime <= 1 ms", StringComparison.Ordinal),
            "budget used up" => sample.Replace("modelCalls <= 4", "modelCalls <= 1", StringComparison.Ordinal),
            _ => sample,
        };
        var file = folder.Write("App.aol", source);
        // Without an answer for the writer, the run stops and leaves the execution open.
        var turns = ending is "cancelled" or "deadline passed"
            ? folder.Write("turns.json", """{ "workItems": { "select": [ { "content": "{\"changes\": [{\"id\": \"[c1]\", \"statement\": \"CSV exports keep the column order.\"}]}" } ] } }""")
            : SamplePath("run", ending == "failed" ? "recorded-turns-invented-change.json" : "recorded-turns.json");
        string[] args =
        [
            "run", "--local", file, "--offering", "writer-model", "--input-file", SamplePath("run", "changes.txt"),
            "--turns", turns, "--quality", SamplePath("run", "quality.json"), "--execution", Id,
        ];
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, Deployment.Compile(source, Tenant, Host, [Reader]).Deployment!.Catalog);

        var printed = Printed(await Run(args, store));
        if (ending == "cancelled")
        {
            Assert.DoesNotContain(printed, line => line.StartsWith("acceptance", StringComparison.Ordinal));
            await using var open = await Served.Start(store, pipeline);
            var running = await open.Execution();
            Assert.Equal(("Running", null), (running.Phase, running.Acceptance));
            var cancelled = await pipeline.SubmitAsync(new CommandEnvelope(
                new CommandId("cancel"), "cancel", CommandTypes.CancelExecution, 1, new SubjectRef(SubjectKinds.Execution, Id), running.Revision,
                new Principal(Reader, CommandOrigin.Human), Tenant, new ExecutionId(Id), new CorrelationId("corr"), null, new CancelExecutionPayload("no longer needed")));
            Assert.True(cancelled.Accepted, cancelled.Message);
        }

        if (ending is "cancelled" or "deadline passed")
        {
            // The deadline is a millisecond after the start, so it has passed when the command line opens the execution again.
            await Task.Delay(20);
            printed = Printed(await Run(args, store));
        }

        var ended = (await store.ExecutionEventsAsync(new ExecutionId(Id)))[^1];
        using var payload = JsonDocument.Parse(ended.PayloadJson);
        await using var api = await Served.Start(store, pipeline);
        var execution = await api.Execution();
        var report = await api.Report();

        Assert.Equal("Execution." + phase, ended.Type);
        Assert.Equal(acceptance, payload.RootElement.GetProperty("acceptance").GetString());
        Assert.Equal((phase, acceptance), (execution.Phase, execution.Acceptance));
        Assert.Equal((phase, acceptance), (report.Phase, report.Acceptance));
        Assert.Equal(["acceptance " + acceptance], printed.Where(line => line.StartsWith("acceptance", StringComparison.Ordinal)));

        var recorded = payload.RootElement.GetProperty("outcome").GetProperty("artifact");
        Assert.Equal(version, recorded.ValueKind == JsonValueKind.Null ? null : recorded.GetProperty("version").GetInt32());
        Assert.Equal(version, execution.Outcome!.Artifact?.Version);
        Assert.Equal(execution.Outcome, report.Outcome);
        Assert.Single(printed, line => line.StartsWith(version is null ? "outcome notes is the output of write, which published nothing" : $"outcome notes is write version {version}", StringComparison.Ordinal));
        Assert.Equal(report.Criteria.Select(criterion => $"criterion {criterion.Criterion}: {criterion.Outcome}"),
            printed.Where(line => line.StartsWith("criterion ", StringComparison.Ordinal)).Select(line => line.Split(',')[0]));
        Assert.Equal(acceptance is "Accepted" or "Rejected" ? 2 : 0, report.Criteria.Count);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] args, IExecutionStore store)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await Cli.Cli.RunAsync(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>What a person sees, from both streams, without the prefix of the error stream.</summary>
    private static string[] Printed((int ExitCode, string Stdout, string Stderr) run) =>
        (run.Stdout + run.Stderr).Split(Environment.NewLine).Select(line => line.StartsWith("aos: ", StringComparison.Ordinal) ? line[5..] : line).ToArray();

    private static string SamplePath(params string[] parts) => AgentOS.Tests.CalibrationFixture.Sample(["ReleaseNotes", .. parts]);

    /// <summary>The API over the store the command line wrote.</summary>
    private sealed class Served(Microsoft.AspNetCore.Builder.WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public static async Task<Served> Start(IExecutionStore store, AdmissionPipeline pipeline)
        {
            var app = ExecutionApi.Create(store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0");
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Tenant.Value);
            client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, Reader.Value);
            return new Served(app, client);
        }

        public async Task<ExecutionResponse> Execution() => (await client.GetFromJsonAsync<ExecutionResponse>($"/v1/executions/{Id}", Json))!;

        public async Task<OutcomeReport> Report() => (await client.GetFromJsonAsync<OutcomeReport>($"/v1/executions/{Id}/outcome", Json))!;

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class Folder : IDisposable
    {
        public Folder() => Directory.CreateDirectory(Path);

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"aos-outcome-test-{Guid.NewGuid():N}");

        public string Write(string name, string content)
        {
            var file = System.IO.Path.Combine(Path, name);
            File.WriteAllText(file, content);
            return file;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
