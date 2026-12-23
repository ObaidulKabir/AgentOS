using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Microsoft.AspNetCore.Builder;
using ModelOutputBatcher = AgentOS.Agent.ModelOutputBatcher;

namespace AgentOS.Client.Tests;

/// <summary>
/// SDK <see cref="AgentOsClient.FollowAsync"/> / <see cref="AgentOsClient.AwaitAsync"/> with <see cref="OutputHandlers"/>
/// opting in to <c>?output=true</c> (ADR-0057, decision 7; DevWeave AOS-W-STREAM-EVENT-API).
/// </summary>
public class StreamOutputClientTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly string FirstPart = new('x', ModelOutputBatcher.MaxBatchChars);
    private const string LastPart = "answer.";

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
    public async Task AwaitAsyncWithOutputHandlersReceivesPartsSeparatelyFromEvents()
    {
        var receivedPart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new StreamingTestGateway(receivedPart);
        await using var host = await Host.StartAsync(gateway);
        var client = host.Client();

        await client.StartAsync(new StartRequest("StreamDemo", "Hi", executionId: "exec-sdk-stream-1"));

        var parts = new List<ModelOutputPart>();
        var resets = new List<ModelOutputReset>();
        var events = new List<ExecutionEvent>();
        var sawPartBeforeComplete = false;
        var handlers = new OutputHandlers(
            OnPart: (part, _) =>
            {
                parts.Add(part);
                if (!events.Any(e => e.Type == "ModelCall.Completed"))
                {
                    sawPartBeforeComplete = true;
                }

                receivedPart.TrySetResult();
                return ValueTask.CompletedTask;
            },
            OnReset: (reset, _) =>
            {
                resets.Add(reset);
                return ValueTask.CompletedTask;
            });

        var outcome = await client.AwaitAsync(
            "exec-sdk-stream-1",
            onEvent: (ev, _) => { events.Add(ev); return ValueTask.CompletedTask; },
            output: handlers);

        Assert.True(outcome.Succeeded);
        Assert.True(sawPartBeforeComplete);
        Assert.NotEmpty(parts);
        Assert.Equal(FirstPart + LastPart, string.Concat(parts.Select(p => p.Text)));
        Assert.Empty(resets);
        Assert.Contains(events, e => e.Type == "Execution.Completed");
    }

    private sealed class StreamingTestGateway(TaskCompletionSource receivedPart) : IInferenceGateway
    {
        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InferenceResponse(request.OfferingId, FirstPart + LastPart));

        public async Task<InferenceResponse> StreamAsync(InferenceRequest request, Action<string> onPart, CancellationToken cancellationToken = default)
        {
            // Flush by size, then keep the attempt open until the SDK actually receives live output.
            onPart(FirstPart);
            await receivedPart.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            onPart(LastPart);
            return new InferenceResponse(request.OfferingId, FirstPart + LastPart);
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;

        private Host(WebApplication app)
        {
            _app = app;
            _http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            _http.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Acme.Value);
            _http.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "reader");
        }

        public static async Task<Host> StartAsync(IInferenceGateway gateway)
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            var reader = new PrincipalId("reader");
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"])],
                [new AccessPrincipal(Acme, reader, PrincipalKind.Human)],
                [
                    new Grant(Acme, reader, AdmissionActions.StartExecution),
                    new Grant(Acme, reader, AdmissionActions.ReadExecution),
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
            return new Host(app);
        }

        public AgentOsClient Client() => new(_http, tokens: null);

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
