using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Resources;
using AgentOS.Runtime.Services;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// Acceptance tests for transport fallback (ADR-0048, AOS-W-PROVIDER-FALLBACK-CHAIN):
/// AC-1 fallback on 5xx/timeout, AC-2 no fallback left stays resumable, AC-3 chain from offerings and each call admitted.
/// </summary>
public sealed class ProviderFallbackTests
{
    private static readonly TenantId Tenant = new("acme");
    private static readonly Principal Host = new(new PrincipalId("runtime"), CommandOrigin.System);

    private const string App = """
        module acme.provider.chain

        artifact Note { body: Text }
        capability Write(topic: Text) -> Note { effects none }

        agent Writer {
          role "Write a note."
          provides Write
          autonomy {
            allow call
            allow publish
          }
        }

        application FallbackApp {
          input topic: Text
          budget { money <= 10 USD }
          objective Produce achievement {
            work compose = Write(topic) by Writer
            outcome note = compose.output
          }
        }
        """;

    private static Deployment Compile()
    {
        var compilation = Deployment.Compile(App, Tenant, Host, callers: []);
        Assert.False(compilation.Diagnostics.HasErrors, string.Join('\n', compilation.Diagnostics.Diagnostics));
        return compilation.Deployment!;
    }

    private static OfferingCatalog CatalogWithFallback() => OfferingCatalog.Parse("""
        {
          "version": "test",
          "offerings": {
            "primary": {
              "modelFamily": "fam-a", "tier": "standard", "contextWindow": 128000,
              "capabilities": [], "fallbackChain": ["backup"]
            },
            "backup": {
              "modelFamily": "fam-b", "tier": "standard", "contextWindow": 128000,
              "capabilities": []
            }
          }
        }
        """);

    // AC-1 + AC-3: transport failure moves to fallback; both calls are journaled; completion names who answered.
    [Fact]
    public async Task TransportFailureMovesToFallbackOfferingAndJournalsBothCalls()
    {
        var deployment = Compile();
        var catalog = CatalogWithFallback();
        var store = new InMemoryExecutionStore();
        var gateway = new FailingThenSucceedingGateway(
            failOffering: "primary",
            failWith: new InferenceException("Offering 'primary' failed: the provider answered 503.", isTransportFailure: true),
            succeedOffering: "backup",
            answer: """{"body":"ok from backup"}""");
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-fallback-ac1");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr"),
            deployment.PlanWith("primary", reserveUsd: 0.5m, offerings: catalog),
            "hello");

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["primary", "backup"], gateway.Attempted.ToArray());
        Assert.Equal("""{"body":"ok from backup"}""", result.State!.LatestArtifact("compose")!.Content);

        var events = await store.ExecutionEventsAsync(executionId);
        var intents = events.Where(e => e.Type == EventTypes.ModelCallIntentRecorded).ToList();
        Assert.Equal(2, intents.Count);
        Assert.Contains("\"offeringId\":\"primary\"", intents[0].PayloadJson);
        Assert.Contains("\"offeringId\":\"backup\"", intents[1].PayloadJson);
        Assert.Contains("\"fallbackFrom\":\"primary\"", intents[1].PayloadJson);
        Assert.Contains("503", intents[1].PayloadJson);

        var completed = Assert.Single(events, e => e.Type == EventTypes.ModelCallCompleted);
        Assert.Contains("\"offeringId\":\"backup\"", completed.PayloadJson);
        Assert.Single(events, e => e.Type == EventTypes.ModelCallFailed);
    }

    // AC-2: with no fallback left, the call fails and the execution stays resumable (Running) until a plan run fails it.
    [Fact]
    public async Task ExhaustedChainLeavesExecutionResumableUntilPlanGivesUp()
    {
        var deployment = Compile();
        var catalog = CatalogWithFallback();
        var store = new InMemoryExecutionStore();
        var gateway = new AlwaysTransportFailGateway();
        var pipeline = new AdmissionPipeline(store, deployment.Catalog);
        var runner = new LocalWorkRunner(pipeline, gateway, maxFailedAttempts: 1);
        var executionId = new ExecutionId("exec-fallback-ac2");
        var plan = deployment.PlanWith("primary", reserveUsd: 0.5m, offerings: catalog);
        var step = new WorkStep(
            plan[0].ApplicationName, plan[0].WorkItemName, plan[0].Assignee, plan[0].Instruction,
            "hello", plan[0].ArtifactType, "primary", plan[0].ReserveUsd,
            FallbackOfferings: catalog.Offerings.Single(o => o.Id == "primary").FallbackChain);

        // A single-step run records the exhausted chain and leaves the execution running (resume-safe).
        var mid = await runner.RunAsync(Tenant, Host, executionId, new CorrelationId("corr"), step);
        Assert.False(mid.Completed);
        Assert.True(mid.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Running, mid.State!.Phase);
        Assert.Equal(["primary", "backup"], gateway.Attempted.ToArray());

        var resumed = await runner.RunPlanAsync(Tenant, Host, executionId, new CorrelationId("corr"), plan, "hello");
        Assert.False(resumed.Completed);
        Assert.True(resumed.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Failed, resumed.State!.Phase);
        Assert.Equal(["primary", "backup"], gateway.Attempted.ToArray()); // no extra provider calls on resume
    }

    // Non-transport failures (4xx / bad body) do not advance the chain.
    [Fact]
    public async Task NonTransportFailureDoesNotAdvanceFallbackChain()
    {
        var deployment = Compile();
        var catalog = CatalogWithFallback();
        var store = new InMemoryExecutionStore();
        var gateway = new AlwaysFailGateway(new InferenceException("Offering 'primary' failed: the provider answered 400.", isTransportFailure: false));
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway, maxFailedAttempts: 1);
        var executionId = new ExecutionId("exec-fallback-4xx");

        var result = await runner.RunPlanAsync(
            Tenant, Host, executionId, new CorrelationId("corr"),
            deployment.PlanWith("primary", reserveUsd: 0.5m, offerings: catalog),
            "hello");

        Assert.False(result.Completed);
        Assert.Equal(["primary"], gateway.Attempted.ToArray());
        Assert.Single(result.State!.ModelCalls, c => c.WorkItemName == "compose");
    }

    [Fact]
    public void OfferingCatalogParsesFallbackChain()
    {
        var catalog = CatalogWithFallback();
        Assert.Equal(["backup"], catalog.Offerings.Single(o => o.Id == "primary").FallbackChain);
        Assert.Null(catalog.Offerings.Single(o => o.Id == "backup").FallbackChain);
    }

    private sealed class FailingThenSucceedingGateway(
        string failOffering, InferenceException failWith, string succeedOffering, string answer) : IInferenceGateway
    {
        public List<string> Attempted { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Attempted.Add(request.OfferingId);
            if (request.OfferingId == failOffering)
            {
                throw failWith;
            }

            if (request.OfferingId != succeedOffering)
            {
                throw new InferenceException($"Unexpected offering '{request.OfferingId}'.");
            }

            return Task.FromResult(new InferenceResponse(request.OfferingId, answer, 0.1m));
        }
    }

    private sealed class AlwaysTransportFailGateway : IInferenceGateway
    {
        public List<string> Attempted { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Attempted.Add(request.OfferingId);
            throw new InferenceException($"Offering '{request.OfferingId}' timed out.", isTransportFailure: true);
        }
    }

    private sealed class AlwaysFailGateway(InferenceException failure) : IInferenceGateway
    {
        public List<string> Attempted { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Attempted.Add(request.OfferingId);
            throw failure;
        }
    }
}
