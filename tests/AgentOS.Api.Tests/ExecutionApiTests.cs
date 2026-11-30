using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Api.Tests;

public class ExecutionApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");

    [Fact]
    public async Task StartExecutionReturnsTheAdmittedEventOnTheTrace()
    {
        await using var api = await RunningApi.Start();

        var response = await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("accepted").GetBoolean());
        Assert.False(body.GetProperty("duplicate").GetBoolean());
        Assert.Equal("Apply", body.GetProperty("decidingStage").GetString());
        Assert.Equal("applied", body.GetProperty("rule").GetString());
        Assert.Equal("exec-1", body.GetProperty("execution").GetProperty("id").GetString());
        Assert.Equal("acme", body.GetProperty("execution").GetProperty("tenant").GetString());
        Assert.Equal("Running", body.GetProperty("execution").GetProperty("phase").GetString());
        Assert.Equal(1, body.GetProperty("execution").GetProperty("revision").GetInt64());
        Assert.Contains(body.GetProperty("trace").EnumerateArray(), stage => stage.GetProperty("stage").GetString() == "StateValidity");

        var trace = await api.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1/events", Json);
        var events = trace.GetProperty("events").EnumerateArray().ToArray();
        var started = Assert.Single(events);
        Assert.Equal("Execution.Started", started.GetProperty("type").GetString());
        Assert.Equal(1, started.GetProperty("sequence").GetInt64());
        Assert.Equal("operator", started.GetProperty("actor").GetString());
        Assert.Equal("Human", started.GetProperty("origin").GetString());
        Assert.Equal("corr-1", started.GetProperty("correlationId").GetString());
        Assert.Equal("summarize", started.GetProperty("payload").GetProperty("applicationName").GetString());
        Assert.Equal(1, trace.GetProperty("revision").GetInt64());
    }

    [Fact]
    public async Task RepeatingTheIdempotencyKeyDoesNotAppendAnotherEvent()
    {
        await using var api = await RunningApi.Start();
        var body = Body();

        var first = await api.Client.PostAsJsonAsync("/v1/executions", body, Json);
        var second = await api.Client.PostAsJsonAsync("/v1/executions", body, Json);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var replay = await second.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(replay.GetProperty("accepted").GetBoolean());
        Assert.True(replay.GetProperty("duplicate").GetBoolean());
        Assert.Equal(1, replay.GetProperty("execution").GetProperty("revision").GetInt64());

        var trace = await api.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1/events", Json);
        Assert.Single(trace.GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task UnknownPrincipalIsUnauthorizedAndWritesNoExecution()
    {
        await using var api = await RunningApi.Start();
        api.Client.DefaultRequestHeaders.Remove(ExecutionApi.PrincipalHeader);
        api.Client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "stranger");

        var response = await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.False(body.GetProperty("accepted").GetBoolean());
        Assert.Equal("unauthenticated", body.GetProperty("rejectionCode").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("execution").ValueKind);
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
        Assert.Empty(await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task PrincipalWithoutAGrantIsForbiddenAndWritesNoExecution()
    {
        await using var api = await RunningApi.Start();
        api.Client.DefaultRequestHeaders.Remove(ExecutionApi.PrincipalHeader);
        api.Client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "intruder");

        var response = await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("forbidden", body.GetProperty("rejectionCode").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("execution").ValueKind);
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task AnotherTenantCannotSeeTheExecutionOrItsTrace()
    {
        await using var api = await RunningApi.Start();
        var started = await api.Client.PostAsJsonAsync("/v1/executions", Body(application: "secret-app"), Json);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);

        using var other = api.ClientFor(Other);
        var execution = await other.GetAsync("/v1/executions/exec-1");
        var trace = await other.GetAsync("/v1/executions/exec-1/events");
        var taken = await other.PostAsJsonAsync("/v1/executions", Body(key: "other-key", application: "other-app"), Json);
        var takenBody = await taken.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, execution.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, trace.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.DoesNotContain("secret-app", takenBody, StringComparison.Ordinal);
        Assert.DoesNotContain("acme", takenBody, StringComparison.Ordinal);
        Assert.Equal(1, (await api.Store.FindExecutionAsync(new ExecutionId("exec-1")))!.Revision);
        Assert.Single(await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task TheTraceShowsALaterAdmittedCommand()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json)).StatusCode);

        var published = await api.Pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("cmd-pub"),
            "publish:exec-1",
            CommandTypes.PublishArtifact,
            1,
            new SubjectRef(SubjectKinds.Execution, "exec-1"),
            1,
            new Principal(new PrincipalId("operator"), CommandOrigin.System),
            Acme,
            new ExecutionId("exec-1"),
            new CorrelationId("corr-1"),
            "cmd-1",
            new PublishArtifactPayload("summarize", "Text", "pinned-1", "a short summary")));
        Assert.True(published.Accepted);

        var trace = await api.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1/events", Json);
        var types = trace.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("type").GetString()).ToArray();
        Assert.Equal(2, types.Length);
        Assert.Equal("Execution.Started", types[0]);
        Assert.Equal("Artifact.Published", types[1]);
        Assert.Equal(2, trace.GetProperty("revision").GetInt64());
    }

    [Fact]
    public async Task TheEventStreamReplaysThenFollowsALaterAdmittedEvent()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json)).StatusCode);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await api.Client.GetAsync(
            "/v1/executions/exec-1/events/stream",
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(body);
        var replay = await ReadEventAsync(reader, timeout.Token);
        Assert.Contains("id: 1", replay, StringComparison.Ordinal);
        Assert.Contains("event: Execution.Started", replay, StringComparison.Ordinal);
        Assert.Contains("\"applicationName\":\"summarize\"", replay, StringComparison.Ordinal);

        var published = await api.Pipeline.SubmitAsync(Publish());
        Assert.True(published.Accepted);

        var followed = await ReadEventAsync(reader, timeout.Token);
        Assert.Contains("id: 2", followed, StringComparison.Ordinal);
        Assert.Contains("event: Artifact.Published", followed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheEventStreamResumesAfterTheLastSequence()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json)).StatusCode);
        Assert.True((await api.Pipeline.SubmitAsync(Publish())).Accepted);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/executions/exec-1/events/stream");
        request.Headers.TryAddWithoutValidation("Last-Event-ID", "1");
        using var response = await api.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(body);
        var resumed = await ReadUntilAsync(reader, "event: Artifact.Published", timeout.Token);
        Assert.DoesNotContain("Execution.Started", resumed, StringComparison.Ordinal);
        Assert.Contains("id: 2", resumed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheEventStreamClosesAfterTheExecutionEnds()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json)).StatusCode);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await api.Client.GetAsync(
            "/v1/executions/exec-1/events/stream",
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(body);
        await ReadEventAsync(reader, timeout.Token);

        var cancelled = await api.Pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("cmd-cancel"),
            "cancel:exec-1",
            CommandTypes.CancelExecution,
            1,
            new SubjectRef(SubjectKinds.Execution, "exec-1"),
            1,
            new Principal(new PrincipalId("operator"), CommandOrigin.System),
            Acme,
            new ExecutionId("exec-1"),
            new CorrelationId("corr-1"),
            null,
            new CancelExecutionPayload("done")));
        Assert.True(cancelled.Accepted, cancelled.Message);

        var rest = await reader.ReadToEndAsync(timeout.Token);
        Assert.Contains("event: Execution.Cancelled", rest, StringComparison.Ordinal);
        Assert.EndsWith("\n\n", rest.Replace("\r\n", "\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherTenantCannotOpenTheEventStream()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(application: "secret-app"), Json)).StatusCode);

        using var other = api.ClientFor(Other);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var response = await other.GetAsync(
            "/v1/executions/exec-1/events/stream",
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        var text = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("secret-app", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANegativeResumePositionIsRejected()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json)).StatusCode);

        var response = await api.Client.GetAsync("/v1/executions/exec-1/events/stream?after=-1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task MissingCallerHeadersAreRejectedBeforeAdmission()
    {
        await using var api = await RunningApi.Start();
        using var bare = new HttpClient { BaseAddress = api.Client.BaseAddress };

        var response = await bare.PostAsJsonAsync("/v1/executions", Body(), Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
        Assert.Empty(await api.Store.TenantRejectionsAsync(Acme));
    }

    private static CommandEnvelope Publish() => new(
        new CommandId("cmd-pub"),
        "publish:exec-1",
        CommandTypes.PublishArtifact,
        1,
        new SubjectRef(SubjectKinds.Execution, "exec-1"),
        1,
        new Principal(new PrincipalId("operator"), CommandOrigin.System),
        Acme,
        new ExecutionId("exec-1"),
        new CorrelationId("corr-1"),
        "cmd-1",
        new PublishArtifactPayload("summarize", "Text", "pinned-1", "a short summary"));

    private static async Task<string> ReadEventAsync(StreamReader reader, CancellationToken cancellation)
    {
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellation);
            Assert.False(line is null, "The event stream closed before a complete event.");
            if (line.Length == 0 && text.Length > 0)
            {
                return text.ToString();
            }

            text.AppendLine(line);
        }
    }

    private static async Task<string> ReadUntilAsync(StreamReader reader, string marker, CancellationToken cancellation)
    {
        var text = new System.Text.StringBuilder();
        while (!text.ToString().Contains(marker, StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(cancellation);
            Assert.False(line is null, "The event stream closed before " + marker);
            text.AppendLine(line);
        }

        return text.ToString();
    }

    private static StartExecutionRequest Body(
        string key = "start:exec-1",
        string execution = "exec-1",
        string application = "summarize",
        string correlation = "corr-1") =>
        new(key, execution, application, correlation, CommandId: "cmd-1");

    private sealed class RunningApi : IAsyncDisposable
    {
        private RunningApi(WebApplication app, HttpClient client, InMemoryExecutionStore store, AdmissionPipeline pipeline)
        {
            App = app;
            Client = client;
            Store = store;
            Pipeline = pipeline;
        }

        public WebApplication App { get; }

        public HttpClient Client { get; }

        public InMemoryExecutionStore Store { get; }

        public AdmissionPipeline Pipeline { get; }

        public static async Task<RunningApi> Start()
        {
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, new AdmissionCatalog(
                [new PrincipalId("operator"), new PrincipalId("intruder")],
                [
                    new Grant(Acme, new PrincipalId("operator"), AdmissionActions.StartExecution),
                    new Grant(Acme, new PrincipalId("operator"), AdmissionActions.PublishArtifact),
                    new Grant(Acme, new PrincipalId("operator"), AdmissionActions.CancelExecution),
                    new Grant(Other, new PrincipalId("operator"), AdmissionActions.StartExecution),
                ]));
            var app = ExecutionApi.Create(store, pipeline, listenUrl: "http://127.0.0.1:0");
            await app.StartAsync();
            var client = ClientFor(app, Acme, "operator");
            return new RunningApi(app, client, store, pipeline);
        }

        public HttpClient ClientFor(TenantId tenant) => ClientFor(App, tenant, "operator");

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }

        private static HttpClient ClientFor(WebApplication app, TenantId tenant, string principal)
        {
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, tenant.Value);
            client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, principal);
            return client;
        }
    }
}
