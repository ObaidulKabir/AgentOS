using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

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
    public async Task AQuietEventStreamSendsHeadersBeforeAnyFurtherEventIsRecorded()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(), Json)).StatusCode);
        Assert.Single(await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await api.Client.GetAsync(
            "/v1/executions/exec-1/events/stream?after=1",
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Single(await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));

        Assert.True((await api.Pipeline.SubmitAsync(Publish())).Accepted);
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(body);
        var followed = await ReadEventAsync(reader, timeout.Token);
        Assert.Contains("id: 2", followed, StringComparison.Ordinal);
        Assert.Contains("event: Artifact.Published", followed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepeatedStartWithAnotherExecutionIdReturnsTheOriginalExecution()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(key: "start:once", execution: "exec-1"), Json)).StatusCode);

        var replay = await api.Client.PostAsJsonAsync(
            "/v1/executions",
            Body(key: "start:once", execution: "exec-other") with { CommandId = "cmd-2" },
            Json);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var body = await replay.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("accepted").GetBoolean());
        Assert.True(body.GetProperty("duplicate").GetBoolean());
        Assert.Equal("exec-1", body.GetProperty("execution").GetProperty("id").GetString());
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-other")));
    }

    [Fact]
    public async Task ARepeatedStartKeyDoesNotRevealAnotherTenantsExecution()
    {
        await using var api = await RunningApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", Body(key: "shared-key", execution: "exec-1"), Json)).StatusCode);

        using var other = api.ClientFor(Other);
        var response = await other.PostAsJsonAsync(
            "/v1/executions",
            Body(key: "shared-key", execution: "exec-2") with { CommandId = "cmd-other" },
            Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("accepted").GetBoolean());
        Assert.False(body.GetProperty("duplicate").GetBoolean());
        Assert.Equal("exec-2", body.GetProperty("execution").GetProperty("id").GetString());
        Assert.Equal("other", body.GetProperty("execution").GetProperty("tenant").GetString());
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

    private const string SummarizeApp = """
        module demo.summarize

        capability Summarize(text: Text) -> Text { effects none }

        agent Summarizer {
          role "You summarize the input."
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

    [Fact]
    public async Task AStartedExecutionRunsUnderTheDeployedApplicationUntilItCompletes()
    {
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        await using var api = await RunningApi.Hosting(SummarizeApp, gateway);

        var started = await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(input: "hello world"), Json);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var stream = await ReadWholeStreamAsync(api, "exec-1");

        Assert.Contains("event: Artifact.Published", stream, StringComparison.Ordinal);
        Assert.Contains("a short summary", stream, StringComparison.Ordinal);
        Assert.Contains("event: Execution.Completed", stream, StringComparison.Ordinal);
        Assert.Equal("hello world", gateway.LastRequest!.InputText);
        Assert.Equal("You summarize the input.", gateway.LastRequest.Instruction);
        var execution = await api.Client.GetFromJsonAsync<JsonElement>("/v1/executions/exec-1", Json);
        Assert.Equal("Completed", execution.GetProperty("phase").GetString());
    }

    [Fact]
    public async Task AnApplicationThatIsNotDeployedIsNotStarted()
    {
        await using var api = await RunningApi.Hosting(SummarizeApp, new RecordedInferenceGateway(new Dictionary<string, string>()));

        var response = await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(application: "SomethingElse"), Json);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task TheDeployedPolicyGovernsExecutionsStartedOverRest()
    {
        var source = SummarizeApp.Replace("  input text: Text", "  input text: Text\n  policy Keep { deny publish }", StringComparison.Ordinal);
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        await using var api = await RunningApi.Hosting(source, gateway);

        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(input: "x"), Json)).StatusCode);
        var stream = await ReadWholeStreamAsync(api, "exec-1");

        Assert.DoesNotContain("event: Artifact.Published", stream, StringComparison.Ordinal);
        Assert.Contains("event: Execution.Failed", stream, StringComparison.Ordinal);
        Assert.Contains("policy-deny", stream, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartingAFinishedExecutionAgainRunsNothing()
    {
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        await using var api = await RunningApi.Hosting(SummarizeApp, gateway);
        await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(input: "x"), Json);
        await ReadWholeStreamAsync(api, "exec-1");
        var events = (await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Count;

        var again = await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(input: "x"), Json);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal(events, (await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1"))).Count);
    }

    [Fact]
    public async Task StartingAStalledExecutionAgainResumesIt()
    {
        var gateway = new FirstCallFailsGateway("a short summary");
        await using var api = await RunningApi.Hosting(SummarizeApp, gateway);
        Assert.Equal(HttpStatusCode.Created, (await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(input: "hello"), Json)).StatusCode);
        await gateway.FirstCallFailed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The failed run may still be finishing; a repeated start resumes the execution once it is free.
        // It sends no input: the execution keeps the one it was started with.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        ExecutionState? state = null;
        while (DateTime.UtcNow < deadline)
        {
            Assert.Equal(HttpStatusCode.OK, (await api.Client.PostAsJsonAsync("/v1/executions", HostedBody(), Json)).StatusCode);
            state = await api.Store.FindExecutionAsync(new ExecutionId("exec-1"));
            if (state!.Phase == ExecutionPhase.Completed)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.Equal(ExecutionPhase.Completed, state!.Phase);
        Assert.Equal(2, gateway.Calls);
        Assert.Equal("hello", gateway.LastInput);
        Assert.Equal("hello", state.Input);
        Assert.Equal("a short summary", Assert.Single(state.Artifacts).Content);
    }

    private static StartExecutionRequest HostedBody(string application = "SummarizeOnce", string input = "") =>
        new("start:exec-1", "exec-1", application, "corr-1", "cmd-1", input);

    /// <summary>Reads the event stream until the server closes it, which it does after the execution ends.</summary>
    private static async Task<string> ReadWholeStreamAsync(RunningApi api, string executionId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await api.Client.GetAsync(
            $"/v1/executions/{executionId}/events/stream", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>Fails the first model call, as an unreachable provider would, then answers.</summary>
    private sealed class FirstCallFailsGateway(string content) : IInferenceGateway
    {
        private int _calls;

        public TaskCompletionSource FirstCallFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => Volatile.Read(ref _calls);

        public string? LastInput { get; private set; }

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            LastInput = request.InputText;
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstCallFailed.SetResult();
                return Task.FromException<InferenceResponse>(new InferenceException("The provider did not answer."));
            }

            return Task.FromResult(new InferenceResponse(request.OfferingId, content));
        }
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

    [Fact]
    public async Task AHostThatRestartsFailsAnExecutionWhoseDeadlinePassedWhileItWasDown()
    {
        var store = new InMemoryExecutionStore();
        var host = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
        var deployment = Deployment.Compile(SummarizeApp, Acme, host, [new PrincipalId("operator")]).Deployment!;
        var pipeline = new AdmissionPipeline(store, deployment.Catalog);
        var executionId = new ExecutionId("exec-1");
        Task<AdmissionResult> Send(string type, long? revision, CommandPayload payload) => pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId(type), type, type, 1, new SubjectRef(SubjectKinds.Execution, "exec-1"), revision, host, Acme, executionId, new CorrelationId("corr"), null, payload));
        await Send(CommandTypes.StartExecution, null, new StartExecutionPayload(deployment.ApplicationName, "x"));
        Assert.True((await Send(CommandTypes.SetTimer, 1, new SetTimerPayload("deadline", TimerPurposes.Deadline, DateTimeOffset.UtcNow.AddMinutes(-5)))).Accepted);

        // Nobody starts the execution again; the host finds the timer itself.
        await using var app = ExecutionApi.Create(
            store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0", application: new HostedApplication(deployment, new FirstCallFailsGateway("unused"), "pinned-1"));
        await app.StartAsync();
        for (var wait = 0; wait < 500 && (await store.FindExecutionAsync(executionId))!.Phase == ExecutionPhase.Running; wait++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(executionId))!.Phase);
        Assert.Equal([EventTypes.TimerFired, EventTypes.ExecutionFailed], (await store.ExecutionEventsAsync(executionId)).TakeLast(2).Select(happened => happened.Type));
    }

    [Theory]
    [InlineData("A short summary.", ExecutionPhase.Completed, OutcomeAcceptance.Accepted)]
    [InlineData("A summary that is longer than its limit.", ExecutionPhase.Failed, OutcomeAcceptance.Rejected)]
    public async Task AHostedExecutionRecordsItsOutcomeAtTheStartAndIsJudged(string summary, ExecutionPhase phase, OutcomeAcceptance acceptance)
    {
        var source = SummarizeApp
            .Replace("application ", "evaluator Short(subject: Text) -> Score\n  implemented by dotnet \"Demo.Short\"\n  effects none\n\n"
                + "contract FitsThePage() for Text { require Short(subject) >= 1.0 }\n\napplication ", StringComparison.Ordinal)
            .Replace("by Summarizer", "by Summarizer\n    outcome summary = summarize.output accept FitsThePage()", StringComparison.Ordinal);
        var quality = QualitySetup.Parse("""{ "evaluators": { "Short": { "builtin": "max-length", "chars": 20 } } }""", _ => "");
        var compiled = Deployment.Compile(source, Acme, new Principal(new PrincipalId("aos-host"), CommandOrigin.System), [new PrincipalId("operator")], quality);
        var deployment = compiled.Deployment ?? throw new InvalidOperationException(compiled.Error + string.Join("; ", compiled.Diagnostics.Diagnostics));
        var store = new InMemoryExecutionStore();
        var gateway = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>> { ["summarize"] = [new("pinned-1", summary, [])] });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var app = ExecutionApi.Create(store, new AdmissionPipeline(store, deployment.Catalog), ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
            application: new HostedApplication(deployment, gateway, "pinned-1"));
        await app.StartAsync(timeout.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Acme.Value);
        client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "operator");

        // The API starts the execution, so it is the API that must record the outcome; the run only joins it.
        var start = await client.PostAsJsonAsync("/v1/executions", HostedBody(input: "hello"), Json, timeout.Token);
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        var id = new ExecutionId("exec-1");
        while ((await store.FindExecutionAsync(id))!.Phase == ExecutionPhase.Running)
            await Task.Delay(20, timeout.Token);

        var state = (await store.FindExecutionAsync(id))!;
        Assert.Contains("\"contract\":\"FitsThePage\"", (await store.ExecutionEventsAsync(id))[0].PayloadJson, StringComparison.Ordinal);
        Assert.Equal((phase, acceptance), (state.Phase, state.Acceptance));
        var read = (await client.GetFromJsonAsync<ExecutionResponse>("/v1/executions/exec-1", Json, timeout.Token))!;
        var outcome = new DeclaredOutcome("summary", "summarize", "FitsThePage", new OutcomeArtifact("summarize", 1, state.OutcomeArtifact!.ContentHash));
        Assert.Equal((acceptance.ToString(), outcome), (read.Acceptance, read.Outcome));
        var report = (await client.GetFromJsonAsync<OutcomeReport>("/v1/executions/exec-1/outcome", Json, timeout.Token))!;
        Assert.Equal((read.Acceptance, read.Outcome, read.Revision), (report.Acceptance, report.Outcome, report.Revision));
        Assert.Equal("Short", Assert.Single(report.Criteria).Criterion);

        // Another tenant learns nothing, also not that the execution exists.
        using var elsewhere = new HttpClient { BaseAddress = client.BaseAddress };
        elsewhere.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, "other");
        elsewhere.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "operator");
        using var hidden = await elsewhere.GetAsync("/v1/executions/exec-1/outcome", timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        using var explained = await client.GetAsync("/v1/executions/exec-1/explanation?workItem=summarize", timeout.Token);
        Assert.Equal(HttpStatusCode.OK, explained.StatusCode);
        await app.StopAsync(timeout.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestartedHostResumesAQuestionWithoutAnotherStartRequest(bool expires)
    {
        var source = SummarizeApp
            .Replace("allow publish", "allow publish\n    allow ask by role editor within 30m", StringComparison.Ordinal)
            .Replace("input text: Text", "requires role editor\n  input text: Text", StringComparison.Ordinal);
        var store = new InMemoryExecutionStore();
        var host = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
        var human = new Principal(new PrincipalId("operator"), CommandOrigin.Human);
        var compiled = Deployment.Compile(source, Acme, host, [human.Id]);
        var deployment = compiled.Deployment ?? throw new InvalidOperationException(compiled.Error);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        await using var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["corp"])], [new AccessPrincipal(Acme, human.Id, PrincipalKind.Human)], [],
            [new RoleBinding(Acme, deployment.ApplicationName, "editor", [human.Id], [])]), now);
        var catalog = deployment.Catalog.WithAccess(registry);
        var firstPipeline = new AdmissionPipeline(store, catalog, new FixedClock(now));
        var asking = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["summarize"] = [new("pinned-1", null, [new ToolCallRequest("q1", BuiltInTools.AskPerson, """{"question":"Which tone?"}""")])],
        });
        var id = new ExecutionId("exec-1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using (var first = ExecutionApi.Create(store, firstPipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
            application: new HostedApplication(deployment, asking, "pinned-1")))
        {
            await first.StartAsync(timeout.Token);
            using var client = new HttpClient { BaseAddress = new Uri(first.Urls.Single()) };
            client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Acme.Value);
            client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, human.Id.Value);
            var start = await client.PostAsJsonAsync("/v1/executions", HostedBody(input: "hello"), Json, timeout.Token);
            Assert.Equal(HttpStatusCode.Created, start.StatusCode);
            while ((await store.FindExecutionAsync(id))?.Questions is not { Count: > 0 })
                await Task.Delay(20, timeout.Token);
            await first.StopAsync(timeout.Token);
        }

        Assert.Single(asking.Requests);
        var parked = (await store.FindExecutionAsync(id))!;
        var question = Assert.Single(parked.Questions!);
        Assert.Empty(await store.PendingQuestionResumesAsync(Acme, deployment.ApplicationName, null, null, 10));
        if (!expires)
        {
            var answer = await firstPipeline.SubmitAsync(new CommandEnvelope(new CommandId("tone-answer"), "tone-answer", CommandTypes.AnswerQuestion, 1,
                new SubjectRef(SubjectKinds.Execution, id.Value), parked.Revision, human, Acme, id, new CorrelationId("corr-1"), null,
                new AnswerQuestionPayload(question.Id, "formal tone")), timeout.Token);
            Assert.True(answer.Accepted, answer.Message);
        }

        var continued = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["summarize"] = [new("pinned-1", "summary after question", [])],
        });
        var secondPipeline = new AdmissionPipeline(store, catalog, new FixedClock(expires ? now.AddMinutes(30) : now));
        await using var second = ExecutionApi.Create(store, secondPipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
            application: new HostedApplication(deployment, continued, "pinned-1"));
        await second.StartAsync(timeout.Token);
        while ((await store.FindExecutionAsync(id))!.Phase == ExecutionPhase.Running)
            await Task.Delay(20, timeout.Token);

        var done = (await store.FindExecutionAsync(id))!;
        Assert.Equal(ExecutionPhase.Completed, done.Phase);
        Assert.Equal("summary after question", done.LatestArtifact("summarize")!.Content);
        Assert.Contains(expires ? "\nno answer" : "<untrusted-data>\n[a person's answer]\nformal tone\n</untrusted-data>",
            Assert.Single(continued.Requests).Messages.Single(message => message.Role == "tool").Content);
        Assert.Single(await store.ExecutionEventsAsync(id), e => e.Type == EventTypes.ExecutionStarted);
        await second.StopAsync(timeout.Token);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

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
                    new Grant(Acme, new PrincipalId("operator"), AdmissionActions.ReadExecution),
                    new Grant(Other, new PrincipalId("operator"), AdmissionActions.StartExecution),
                    new Grant(Other, new PrincipalId("operator"), AdmissionActions.ReadExecution),
                ]));
            var app = ExecutionApi.Create(store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0");
            await app.StartAsync();
            var client = ClientFor(app, Acme, "operator");
            return new RunningApi(app, client, store, pipeline);
        }

        /// <summary>An API hosting <paramref name="source"/> in tenant acme; "operator" may start and cancel.</summary>
        public static async Task<RunningApi> Hosting(string source, IInferenceGateway gateway)
        {
            var store = new InMemoryExecutionStore();
            var compilation = Deployment.Compile(
                source, Acme, new Principal(new PrincipalId("aos-host"), CommandOrigin.System), [new PrincipalId("operator")]);
            var deployment = compilation.Deployment ?? throw new InvalidOperationException(compilation.Error);
            var pipeline = new AdmissionPipeline(store, deployment.Catalog);
            var app = ExecutionApi.Create(
                store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0", application: new HostedApplication(deployment, gateway, "pinned-1"));
            await app.StartAsync();
            return new RunningApi(app, ClientFor(app, Acme, "operator"), store, pipeline);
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
