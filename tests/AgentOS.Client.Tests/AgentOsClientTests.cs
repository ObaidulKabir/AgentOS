using System.Net;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Api;

namespace AgentOS.Client.Tests;

/// <summary>The client against the real API host, with tokens from a test issuer (AOS-REQ-CLIENT-SDK).</summary>
public class AgentOsClientTests
{
    /// <summary>Each test has its own limit, so one that hangs fails alone.</summary>
    private readonly CancellationToken _soon = new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    // AC-1

    [Fact]
    public async Task AStartReturnsTheAdmittedExecutionAndRepeatingItReturnsTheSameOne()
    {
        await using var host = await TestHost.Start();
        var client = host.Client();
        var request = new StartRequest("summarize", "hello", executionId: "exec-1", idempotencyKey: "order-7");

        var first = await client.StartAsync(request, _soon);
        var again = await client.StartAsync(new StartRequest("summarize", "hello", executionId: "exec-1", idempotencyKey: "order-7"), _soon);

        Assert.False(first.Duplicate);
        Assert.Equal(("exec-1", "acme", "summarize", "Running", "hello"),
            (first.Execution.Id, first.Execution.Tenant, first.Execution.ApplicationName, first.Execution.Phase, first.Execution.Input));
        Assert.Equal("Apply", first.DecidingStage);
        Assert.Contains(first.Trace, stage => stage.Stage == "Permission");
        Assert.True(again.Duplicate);
        Assert.Equal(first.Execution, again.Execution);
        var started = Assert.Single(await host.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));
        Assert.Equal("test:runner", started.Actor.Id.Value);
    }

    [Fact]
    public async Task ARequestKeepsTheIdentityItWasCreatedWith()
    {
        await using var host = await TestHost.Start();
        var client = host.Client();
        var request = new StartRequest("summarize");

        var first = await client.StartAsync(request, _soon);
        var again = await client.StartAsync(request, _soon);

        Assert.True(again.Duplicate);
        Assert.Equal(first.Execution.Id, again.Execution.Id);
        Assert.NotEqual(request.ExecutionId, new StartRequest("summarize").ExecutionId);
    }

    [Fact]
    public async Task AKeyUsedForAnotherExecutionReturnsTheOriginalAndStartsNothing()
    {
        await using var host = await TestHost.Start();
        var client = host.Client();
        await client.StartAsync(new StartRequest("summarize", executionId: "exec-1", idempotencyKey: "order-7"), _soon);

        // The key names the execution it first started, whatever id the repeat gives (ADR-0052).
        var again = await client.StartAsync(new StartRequest("summarize", executionId: "exec-2", idempotencyKey: "order-7"), _soon);

        Assert.True(again.Duplicate);
        Assert.Equal("exec-1", again.Execution.Id);
        Assert.Null(await host.Store.FindExecutionAsync(new ExecutionId("exec-2")));
        Assert.Throws<ArgumentException>(() => new StartRequest("summarize", idempotencyKey: "order-7"));
    }

    // AC-2

    [Fact]
    public async Task AwaitingFollowsAHostedExecutionUntilItCompletes()
    {
        await using var host = await TestHost.Start(TestHost.SummarizeApp);
        var client = host.Client();
        var seen = new List<ExecutionEvent>();

        var started = await client.StartAsync(new StartRequest("SummarizeOnce", "hello world"), _soon);
        var outcome = await client.AwaitAsync(started.Execution.Id, Collect(seen), cancellationToken: _soon);

        Assert.True(outcome.Succeeded);
        Assert.Equal("Execution.Completed", outcome.EndEvent!.Type);
        Assert.Equal(await SequencesAsync(host, started.Execution.Id), seen.Select(item => item.Sequence));
        Assert.Contains(seen, item => item.Type == "Artifact.Published" && item.Payload.GetRawText().Contains("a short summary", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ADroppedStreamResumesAfterTheLastEventWithoutRepeatingOne(bool abruptly, bool alreadyEnded)
    {
        await using var host = await TestHost.Start(TestHost.SummarizeApp);
        var handler = new CuttingHandler(cuts: 3, abruptly);
        var client = host.Client(handler: handler);
        var seen = new List<ExecutionEvent>();

        var started = await client.StartAsync(new StartRequest("SummarizeOnce", "hello world"), _soon);
        if (alreadyEnded)
        {
            await host.Client().AwaitAsync(started.Execution.Id, cancellationToken: _soon);
        }

        var outcome = await client.AwaitAsync(started.Execution.Id, Collect(seen), cancellationToken: _soon);

        Assert.True(outcome.Succeeded);
        Assert.Equal(await SequencesAsync(host, started.Execution.Id), seen.Select(item => item.Sequence));
        Assert.Equal([null, "1", "2", "3"], handler.Opened);
    }

    [Fact]
    public async Task AFailedExecutionIsAnOutcomeThatSaysWhy()
    {
        var denied = TestHost.SummarizeApp.Replace("  input text: Text", "  input text: Text\n  policy Keep { deny publish }", StringComparison.Ordinal);
        await using var host = await TestHost.Start(denied);
        var client = host.Client();

        var started = await client.StartAsync(new StartRequest("SummarizeOnce", "x"), _soon);
        var outcome = await client.AwaitAsync(started.Execution.Id, cancellationToken: _soon);

        Assert.False(outcome.Succeeded);
        Assert.Equal("Failed", outcome.Execution.Phase);
        Assert.Equal("Execution.Failed", outcome.EndEvent!.Type);
    }

    // ADR-0063, points 4, 8 and 9. The recording always answers "a short summary", which is 15 characters.

    [Theory]
    [InlineData(20, "Completed", "Accepted", "Passed", null)]
    [InlineData(10, "Failed", "Rejected", "Failed", "Unknown")]
    public async Task AnEndedExecutionSaysHowItsOutcomeStands(int limit, string phase, string acceptance, string result, string? cause)
    {
        await using var host = await TestHost.Start(JudgedApp, $$"""{ "evaluators": { "Short": { "builtin": "max-length", "chars": {{limit}} } } }""");
        var client = host.Client();

        var started = await client.StartAsync(new StartRequest("SummarizeOnce", "x"), _soon);
        var outcome = await client.AwaitAsync(started.Execution.Id, cancellationToken: _soon);
        var report = await client.GetOutcomeAsync(started.Execution.Id, _soon);

        Assert.Equal((phase, acceptance), (outcome.Execution.Phase, outcome.Execution.Acceptance));
        Assert.Equal(acceptance, outcome.EndEvent!.Payload.GetProperty("acceptance").GetString());
        var artifact = (await host.Store.FindExecutionAsync(new ExecutionId(started.Execution.Id)))!.LatestArtifact("summarize")!;
        Assert.Equal(new DeclaredOutcome("summary", "summarize", "FitsThePage", new OutcomeArtifact("summarize", 1, artifact.ContentHash)), outcome.Execution.Outcome);

        Assert.Equal((outcome.Execution.Id, outcome.Execution.Revision, phase, acceptance), (report.ExecutionId, report.Revision, report.Phase, report.Acceptance));
        Assert.Equal(outcome.Execution.Outcome, report.Outcome);
        var criterion = Assert.Single(report.Criteria);
        Assert.Equal(("Short", result, true, ">=", 1m, null), (criterion.Criterion, criterion.Outcome, criterion.Mandatory, criterion.Operator, criterion.Threshold, criterion.Judge));
        Assert.NotEmpty(criterion.Evidence);
        Assert.Equal(result == "Failed" ? ["Short"] : [], report.NotPassed);
        Assert.Empty(report.FedBy);
        Assert.Equal(cause, report.Cause);
    }

    [Fact]
    public async Task AnOlderClientReadsTheNewAnswerAndThisClientReadsAnOlderOne()
    {
        await using var host = await TestHost.Start(JudgedApp, """{ "evaluators": { "Short": { "builtin": "max-length", "chars": 20 } } }""");
        string body = "";
        var started = await host.Client().StartAsync(new StartRequest("SummarizeOnce", "x"), _soon);
        await host.Client().AwaitAsync(started.Execution.Id, cancellationToken: _soon);
        using (var recorder = new RecordingHandler(text => body = text))
        {
            await host.Client(handler: recorder).GetExecutionAsync(started.Execution.Id, _soon);
        }

        Assert.Contains("\"acceptance\":\"Accepted\"", body, StringComparison.Ordinal);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var known = JsonSerializer.Deserialize<OlderExecution>(body, web)!;
        Assert.Equal((started.Execution.Id, "acme", "SummarizeOnce", "Completed", "x"), (known.Id, known.Tenant, known.ApplicationName, known.Phase, known.Input));

        var older = JsonSerializer.Serialize(new OlderExecution("exec-1", "acme", "SummarizeOnce", "Completed", 7, "x"), web);
        using var http = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(older, System.Text.Encoding.UTF8, "application/json") });
        var read = await new AgentOsClient(http, null).GetExecutionAsync("exec-1", _soon);
        Assert.Equal(new Execution("exec-1", "acme", "SummarizeOnce", "Completed", 7, "x"), read);
        Assert.Equal((null, null), (read.Acceptance, read.Outcome));
    }

    /// <summary>The answer about an execution as clients knew it before outcomes were judged.</summary>
    private sealed record OlderExecution(string Id, string Tenant, string ApplicationName, string Phase, long Revision, string Input);

    private sealed class RecordingHandler(Action<string> read) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            read(await response.Content.ReadAsStringAsync(cancellationToken));
            return response;
        }
    }

    private static string JudgedApp => TestHost.SummarizeApp
        .Replace("application ", """
            evaluator Short(subject: Text) -> Score
              implemented by dotnet "Demo.Short"
              effects none

            contract FitsThePage() for Text { require Short(subject) >= 1.0 }

            """ + "\napplication ", StringComparison.Ordinal)
        .Replace("by Summarizer", "by Summarizer\n    outcome summary = summarize.output accept FitsThePage()", StringComparison.Ordinal);

    [Fact]
    public async Task AwaitingFromTheEndEventReturnsAtOnce()
    {
        await using var host = await TestHost.Start();
        var client = host.Client();
        await client.StartAsync(new StartRequest("summarize", executionId: "exec-1"), _soon);
        await host.CancelAsync("exec-1");
        var seen = new List<ExecutionEvent>();

        var outcome = await client.AwaitAsync("exec-1", Collect(seen), after: 2, _soon);

        Assert.Equal("Cancelled", outcome.Execution.Phase);
        Assert.Null(outcome.EndEvent);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task ASilentStreamIsOpenedAgainAndIsNotAFailure()
    {
        await using var host = await TestHost.Start();
        var handler = new CuttingHandler(cuts: 0, abruptly: false);
        var client = host.Client(handler: handler, options: TestHost.Fast(maxReconnects: 1, idle: TimeSpan.FromMilliseconds(100)));
        await client.StartAsync(new StartRequest("summarize", executionId: "exec-1"), _soon);

        var waiting = client.AwaitAsync("exec-1", cancellationToken: _soon);
        while (handler.Opened.Count < 5 && !waiting.IsCompleted)
        {
            await Task.Delay(10, _soon);
        }

        await host.CancelAsync("exec-1");
        Assert.Equal("Cancelled", (await waiting).Execution.Phase);
    }

    [Fact]
    public async Task AHostThatStaysAwayEndsTheWaitWithThePositionToResumeFrom()
    {
        await using var host = await TestHost.Start();
        var client = host.Client(options: TestHost.Fast(maxReconnects: 2));
        await client.StartAsync(new StartRequest("summarize", executionId: "exec-1"), _soon);
        var first = new TaskCompletionSource();

        var waiting = client.AwaitAsync("exec-1", (_, _) => { first.TrySetResult(); return ValueTask.CompletedTask; }, cancellationToken: _soon);
        await first.Task.WaitAsync(_soon);
        await host.StopAsync();

        var lost = await Assert.ThrowsAsync<AgentOsConnectionException>(() => waiting);
        Assert.Equal(1, lost.LastSequence);
    }

    [Fact]
    public async Task CancellingTheWaitStopsItAndLeavesTheExecutionRunning()
    {
        await using var host = await TestHost.Start();
        var client = host.Client();
        await client.StartAsync(new StartRequest("summarize", executionId: "exec-1"), _soon);
        using var stop = new CancellationTokenSource();

        var waiting = client.AwaitAsync("exec-1", (_, _) => { stop.Cancel(); return ValueTask.CompletedTask; }, cancellationToken: stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal("Running", (await client.GetExecutionAsync("exec-1", _soon)).Phase);
    }

    // AC-3, the client's part

    [Fact]
    public async Task ATokenTheServerCallsInvalidIsReplacedOnce()
    {
        await using var host = await TestHost.Start();
        var tokens = new StubTokens("stale", host.Issuer.Sign("runner"));

        var started = await host.Client(tokens).StartAsync(new StartRequest("summarize"), _soon);

        Assert.False(started.Duplicate);
        Assert.Equal([null, "stale"], tokens.Rejected);
    }

    [Fact]
    public void ATokenIsNeverSentOverPlainHttpToAnotherMachine()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://agentos.example/") };

        Assert.Throws<ArgumentException>(() => new AgentOsClient(http, new StubTokens("t")));
    }

    // AC-4

    [Fact]
    public async Task AnInvalidTokenIsUnauthenticated()
    {
        await using var host = await TestHost.Start();
        var tokens = new StubTokens("stale-1", "stale-2", "stale-3");

        var refused = await Assert.ThrowsAsync<UnauthenticatedException>(() => host.Client(tokens).StartAsync(new StartRequest("summarize"), _soon));

        Assert.Equal("Authentication", refused.DecidingStage);
        Assert.Equal(2, tokens.Rejected.Count);
        Assert.DoesNotContain("stale-", refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallerWithoutAGrantIsForbiddenByThePermissionStage()
    {
        await using var host = await TestHost.Start();

        var byAdmission = await Assert.ThrowsAsync<ForbiddenException>(() => host.Client("idle").StartAsync(new StartRequest("summarize"), _soon));
        var unregistered = await Assert.ThrowsAsync<ForbiddenException>(() => host.Client("stranger").StartAsync(new StartRequest("summarize"), _soon));

        Assert.Equal(("Permission", "no-grant", "forbidden"), (byAdmission.DecidingStage, byAdmission.Rule, byAdmission.RejectionCode));
        Assert.Equal(("Permission", null), (unregistered.DecidingStage, unregistered.Rule));
    }

    [Fact]
    public async Task ReadingWithoutTheRightIsForbiddenAndAnUnknownExecutionIsNotFound()
    {
        await using var host = await TestHost.Start();
        var starter = host.Client("starter");
        await starter.StartAsync(new StartRequest("summarize", executionId: "exec-1"), _soon);

        var forbidden = await Assert.ThrowsAsync<ForbiddenException>(() => starter.AwaitAsync("exec-1", cancellationToken: _soon));
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => host.Client().AwaitAsync("exec-9", cancellationToken: _soon));
        Assert.Equal("Permission", (await Assert.ThrowsAsync<ForbiddenException>(() => starter.GetOutcomeAsync("exec-1", _soon))).DecidingStage);
        Assert.Equal("Lookup", (await Assert.ThrowsAsync<NotFoundException>(() => host.Client().GetOutcomeAsync("exec-9", _soon))).DecidingStage);

        Assert.Equal("Permission", forbidden.DecidingStage);
        Assert.Equal("Lookup", missing.DecidingStage);
    }

    [Fact]
    public async Task AConflictingStartNamesTheStageThatRejectedIt()
    {
        await using var host = await TestHost.Start();
        var client = host.Client();
        await client.StartAsync(new StartRequest("summarize", executionId: "exec-1"), _soon);

        var refused = await Assert.ThrowsAsync<CommandRejectedException>(() =>
            client.StartAsync(new StartRequest("summarize", executionId: "exec-1", idempotencyKey: "another"), _soon));

        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("StateValidity", refused.DecidingStage);
    }

    [Theory]
    [InlineData("Policy", "policy-deny", "policy")]
    [InlineData("Budget", "budget-exhausted", "budget")]
    public async Task AGovernanceRejectionNamesItsStage(string stage, string rule, string code)
    {
        // The host's own answer type, so a change of its shape breaks this test.
        using var http = Stubbed(_ => StubHandler.Json(HttpStatusCode.BadRequest, new AdmissionResponse(false, false, stage, rule, code, "Not allowed.", null, [])));

        var refused = await Assert.ThrowsAsync<CommandRejectedException>(() => new AgentOsClient(http, null).StartAsync(new StartRequest("summarize"), _soon));

        Assert.Equal((stage, rule, code), (refused.DecidingStage, refused.Rule, refused.RejectionCode));
        Assert.Contains(stage, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusalThatIsNotJsonStillSurfacesAsATypedError()
    {
        using var http = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway</html>") });

        var refused = await Assert.ThrowsAsync<AgentOsApiException>(() => new AgentOsClient(http, null).StartAsync(new StartRequest("summarize"), _soon));

        Assert.Equal((HttpStatusCode.BadGateway, "Host"), (refused.Status, refused.DecidingStage));
    }

    private static HttpClient Stubbed(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new StubHandler(answer)) { BaseAddress = new Uri("https://agentos.example/") };

    private static Func<ExecutionEvent, CancellationToken, ValueTask> Collect(List<ExecutionEvent> seen) => (item, _) =>
    {
        seen.Add(item);
        return ValueTask.CompletedTask;
    };

    private static async Task<IEnumerable<long>> SequencesAsync(TestHost host, string executionId) =>
        (await host.Store.ExecutionEventsAsync(new ExecutionId(executionId))).Select(item => item.Sequence);
}
