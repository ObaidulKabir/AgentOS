using AgentOS.Abstractions;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Resources;
using AgentOS.Runtime.Services;

namespace AgentOS.Runtime.Services.Tests;

public class DeclaredAttemptsLimitRunnerTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("aos-host"), CommandOrigin.System);

    [Fact]
    public async Task ApplicationDeclaredAttemptLimitOfTwoFailsExecutionAfterTwoFailedAttempts()
    {
        var deployment = CompileApp("attempts max 2", policyBlock: "");
        Assert.Equal(2, deployment.MaxModelCallAttempts);
        Assert.Equal(2, Assert.Single(deployment.PlanWith("pinned-1")).MaxFailedAttempts);

        var store = new InMemoryExecutionStore();
        var gateway = new AlwaysFailingGateway("provider 503");
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-attempts-2");
        var plan = deployment.PlanWith("pinned-1");

        var first = await runner.RunPlanAsync(Acme, Host, executionId, new CorrelationId("c1"), plan, "topic");
        Assert.False(first.Completed);
        Assert.False(first.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Running, (await store.FindExecutionAsync(executionId))!.Phase);

        var second = await runner.RunPlanAsync(Acme, Host, executionId, new CorrelationId("c2"), plan, "topic");
        Assert.False(second.Completed);
        Assert.True(second.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(executionId))!.Phase);
        Assert.Equal(2, gateway.Attempts);
    }

    [Fact]
    public async Task PolicyWithLowerAttemptLimitWinsOverApplicationLimit()
    {
        var deployment = CompileApp("attempts max 3", policyBlock: "policy strict { attempts max 1 }");
        Assert.Equal(1, deployment.MaxModelCallAttempts);

        var store = new InMemoryExecutionStore();
        var gateway = new AlwaysFailingGateway("provider 503");
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-policy-lower");
        var plan = deployment.PlanWith("pinned-1");

        var first = await runner.RunPlanAsync(Acme, Host, executionId, new CorrelationId("c1"), plan, "topic");
        Assert.False(first.Completed);
        Assert.True(first.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(executionId))!.Phase);
        Assert.Equal(1, gateway.Attempts);
    }

    [Fact]
    public async Task PolicyWithHigherAttemptLimitNeverRaisesApplicationLimit()
    {
        var deployment = CompileApp("attempts max 2", policyBlock: "policy lenient { attempts max 5 }");
        Assert.Equal(2, deployment.MaxModelCallAttempts);

        var store = new InMemoryExecutionStore();
        var gateway = new AlwaysFailingGateway("provider 503");
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-policy-higher");
        var plan = deployment.PlanWith("pinned-1");

        var first = await runner.RunPlanAsync(Acme, Host, executionId, new CorrelationId("c1"), plan, "topic");
        Assert.False(first.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Running, (await store.FindExecutionAsync(executionId))!.Phase);

        var second = await runner.RunPlanAsync(Acme, Host, executionId, new CorrelationId("c2"), plan, "topic");
        Assert.True(second.ModelCallGaveUp);
        Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(executionId))!.Phase);
        Assert.Equal(2, gateway.Attempts);
    }

    [Fact]
    public async Task DeclaredLimitStillMovesToTheFallbackOfferingAfterTheOfferingUsesItsAttempts()
    {
        var deployment = CompileApp("attempts max 1", policyBlock: "");
        var catalog = OfferingCatalog.Parse("""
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
        var store = new InMemoryExecutionStore();
        var gateway = new FailingThenSucceedingGateway();
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, deployment.Catalog), gateway);
        var executionId = new ExecutionId("exec-attempts-fallback");

        var result = await runner.RunPlanAsync(
            Acme, Host, executionId, new CorrelationId("c1"),
            deployment.PlanWith("primary", offerings: catalog),
            "topic");

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(["primary", "backup"], gateway.Attempted.ToArray());
    }

    private static Deployment CompileApp(string attemptsClause, string policyBlock)
    {
        var source = $$"""
            module acme.attempts

            capability Draft(topic: Text) -> Text { effects none }

            agent Writer {
              role "Write a note."
              provides Draft
              autonomy {
                allow call
                allow publish
              }
            }

            application AttemptsDemo {
              input topic: Text
              {{attemptsClause}}
              {{policyBlock}}
              objective main achievement {
                work write = Draft(topic) by Writer
              }
            }
            """;

        var compiled = Deployment.Compile(source, Acme, Host, []);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private sealed class AlwaysFailingGateway(string reason) : IInferenceGateway
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            throw new InferenceException(reason);
        }
    }

    private sealed class FailingThenSucceedingGateway : IInferenceGateway
    {
        public List<string> Attempted { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Attempted.Add(request.OfferingId);
            if (request.OfferingId == "primary")
            {
                throw new InferenceException("Offering 'primary' failed: the provider answered 503.", isTransportFailure: true);
            }

            return Task.FromResult(new InferenceResponse(request.OfferingId, "ok from backup", 0.1m));
        }
    }
}
