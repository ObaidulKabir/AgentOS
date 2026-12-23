using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Api.Tests;

/// <summary>
/// Live model output streaming on <c>/v1/executions/{id}/events/stream?output=true</c> (ADR-0057, decisions 7 to 9;
/// DevWeave AOS-W-STREAM-EVENT-API).
/// </summary>
public class StreamOutputApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");

    private const string SummarizeApp = """
        module demo.stream

        capability Summarize(text: Text) -> Text { effects none }

        agent Summarizer {
          role "You summarize the input."
          provides Summarize
          autonomy {
            allow call
            allow publish
          }
        }

        application StreamDemo {
          input text: Text
          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
          }
        }
        """;

    [Fact]
    public async Task OutputTrueStreamsPartsBeforeCompletionWithoutIdAndMatchesJournaledResponse()
    {
        var firstPartPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new ControlledStreamingGateway(firstPartPublished, allowFinish);
        await using var host = await StreamHost.StartAsync(gateway);

        var start = await host.ClientFor(Acme, "reader").PostAsJsonAsync("/v1/executions", new
        {
            idempotencyKey = "start-stream-1",
            executionId = "exec-stream-1",
            applicationName = "StreamDemo",
            correlationId = "corr-1",
            input = "Input text",
        }, Json);
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        // Wait until the first chunk is published to the relay (mid-answer) before subscribing to verify catch-up + live streaming.
        await firstPartPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var sseClient = host.ClientFor(Acme, "reader");
        using var response = await sseClient.GetAsync("/v1/executions/exec-stream-1/events/stream?output=true", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var body = await response.Content.ReadAsStreamAsync();
        var parts = new List<(string? EventId, string WorkItem, int Offset, string Text)>();
        var events = new List<(string? EventId, string Type)>();
        var sawPartBeforeComplete = false;
        var completedSeen = false;

        await foreach (var item in SseParser.Create(body).EnumerateAsync())
        {
            if (item.EventType == "output")
            {
                // ADR-0057 decision 7: output SSE frames carry NO id field.
                Assert.True(string.IsNullOrEmpty(item.EventId));
                var doc = JsonDocument.Parse(item.Data).RootElement;
                parts.Add((item.EventId, doc.GetProperty("workItemName").GetString()!, doc.GetProperty("offset").GetInt32(), doc.GetProperty("text").GetString()!));
                if (!completedSeen)
                {
                    sawPartBeforeComplete = true;
                    allowFinish.TrySetResult();
                }
            }
            else
            {
                events.Add((item.EventId, item.EventType));
                if (item.EventType == EventTypes.ModelCallCompleted)
                {
                    completedSeen = true;
                }
            }
        }

        // AC-1: reader received parts before ModelCall.Completed, and parts joined equal the journaled response.
        Assert.True(sawPartBeforeComplete);
        Assert.True(parts.Count >= 2);
        Assert.Equal("Hello, world!", string.Concat(parts.Select(p => p.Text)));
        Assert.Equal(0, parts[0].Offset);

        var finalState = await host.Store.FindExecutionAsync(new ExecutionId("exec-stream-1"));
        Assert.Equal("Hello, world!", finalState!.ModelCallOf("summarize")!.Content);

        // Resuming with Last-Event-ID after parts were sent replays events strictly after that sequence.
        var lastSeq = long.Parse(events[1].EventId!);
        using var resumeReq = new HttpRequestMessage(HttpMethod.Get, "/v1/executions/exec-stream-1/events/stream?output=true");
        resumeReq.Headers.TryAddWithoutValidation("Last-Event-ID", lastSeq.ToString());
        using var resumeResp = await sseClient.SendAsync(resumeReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
        await using var resumeBody = await resumeResp.Content.ReadAsStreamAsync();
        var replayed = new List<long>();
        await foreach (var item in SseParser.Create(resumeBody).EnumerateAsync())
        {
            Assert.NotEqual("output", item.EventType);
            replayed.Add(long.Parse(item.EventId!));
        }

        Assert.Equal(events.Skip(2).Select(e => long.Parse(e.EventId!)), replayed);
    }

    [Fact]
    public async Task WithoutOutputTrueNoOutputEventsAreSentAndUnauthorizedCallersReceiveNothing()
    {
        var firstPartPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new ControlledStreamingGateway(firstPartPublished, allowFinish);
        await using var host = await StreamHost.StartAsync(gateway);

        var start = await host.ClientFor(Acme, "reader").PostAsJsonAsync("/v1/executions", new
        {
            idempotencyKey = "start-stream-2",
            executionId = "exec-stream-2",
            applicationName = "StreamDemo",
            correlationId = "corr-2",
            input = "Secret input",
        }, Json);
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        await firstPartPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // AC-3: a caller without ReadExecution (403) and a caller from another tenant (404) receive nothing.
        var forbidden = await host.ClientFor(Acme, "noread").GetAsync("/v1/executions/exec-stream-2/events/stream?output=true");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.DoesNotContain("Hello", await forbidden.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var otherTenant = await host.ClientFor(Other, "outsider").GetAsync("/v1/executions/exec-stream-2/events/stream?output=true");
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
        Assert.Equal("", await otherTenant.Content.ReadAsStringAsync());

        // Connection without ?output=true receives only execution events, zero 'output' frames.
        allowFinish.TrySetResult();
        using var plainResp = await host.ClientFor(Acme, "reader").GetAsync("/v1/executions/exec-stream-2/events/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, plainResp.StatusCode);
        await using var plainBody = await plainResp.Content.ReadAsStreamAsync();
        var types = new List<string>();
        await foreach (var item in SseParser.Create(plainBody).EnumerateAsync())
        {
            types.Add(item.EventType);
        }

        Assert.DoesNotContain("output", types);
        Assert.DoesNotContain("output-reset", types);
        Assert.Contains(EventTypes.ExecutionCompleted, types);
    }

    private sealed class ControlledStreamingGateway(TaskCompletionSource firstPartPublished, TaskCompletionSource allowFinish) : IInferenceGateway
    {
        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InferenceResponse(request.OfferingId, "Hello, world!"));

        public async Task<InferenceResponse> StreamAsync(InferenceRequest request, Action<string> onPart, CancellationToken cancellationToken = default)
        {
            onPart("Hello, ");
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);
            onPart(""); // trigger elapsed batch flush on next non-empty if needed
            // Push enough to flush immediately via batch interval on the next tiny chunk.
            onPart("w");
            firstPartPublished.TrySetResult();
            await allowFinish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            onPart("orld!");
            return new InferenceResponse(request.OfferingId, "Hello, world!");
        }
    }

    private sealed class StreamHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _url;
        private readonly List<HttpClient> _clients = [];

        private StreamHost(WebApplication app, InMemoryExecutionStore store)
        {
            _app = app;
            Store = store;
            _url = new Uri(app.Urls.Single());
        }

        public InMemoryExecutionStore Store { get; }

        public static async Task<StreamHost> StartAsync(IInferenceGateway gateway)
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            var reader = new PrincipalId("reader");
            var noRead = new PrincipalId("noread");
            var outsider = new PrincipalId("outsider");
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"]), new AccessTenant(Other, ["local"])],
                [
                    new AccessPrincipal(Acme, reader, PrincipalKind.Human),
                    new AccessPrincipal(Acme, noRead, PrincipalKind.Human),
                    new AccessPrincipal(Other, outsider, PrincipalKind.Human),
                ],
                [
                    new Grant(Acme, reader, AdmissionActions.StartExecution),
                    new Grant(Acme, reader, AdmissionActions.ReadExecution),
                    new Grant(Acme, noRead, AdmissionActions.StartExecution),
                    new Grant(Other, outsider, AdmissionActions.ReadExecution),
                ],
                []), DateTimeOffset.UtcNow);

            var hostPrincipal = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
            var compilation = Deployment.Compile(SummarizeApp, Acme, hostPrincipal, [reader]);
            var deployment = compilation.Deployment!;
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, deployment.Catalog.WithAccess(registry));
            var app = ExecutionApi.Create(
                store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
                application: new HostedApplication(deployment, gateway, "offering-1"));
            await app.StartAsync();
            return new StreamHost(app, store);
        }

        public HttpClient ClientFor(TenantId tenant, string principal)
        {
            var http = new HttpClient { BaseAddress = _url };
            http.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, tenant.Value);
            http.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, principal);
            _clients.Add(http);
            return http;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients)
                client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
