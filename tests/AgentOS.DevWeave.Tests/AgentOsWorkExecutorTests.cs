using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.DevWeave;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using DevWeave.AgentClient;

namespace AgentOS.DevWeave.Tests;

public class AgentOsWorkExecutorTests
{
    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Issuer = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly DevWeaveWorkMapping Mapping = new("SummarizeOnce", "Summarizer", "text", "pinned-1");

    private static ClaimedWork Work(string key = "W-1", string description = "Summarize the checkout notes. Acceptance: three bullet points.") =>
        new(Guid.NewGuid(), key, "Summarize the checkout notes", description, [], false, JsonDocument.Parse("{}").RootElement);

    private static (AgentOsWorkExecutor Executor, InMemoryExecutionStore Store, RecordedInferenceGateway Gateway) Build(
        Dictionary<string, string> responses, DevWeaveWorkMapping? mapping = null)
    {
        var store = new InMemoryExecutionStore();
        var summarizer = new PrincipalId("Summarizer");
        var grants = new List<Grant>
        {
            new(Tenant, Issuer.Id, AdmissionActions.StartExecution),
            new(Tenant, Issuer.Id, AdmissionActions.PublishArtifact),
            new(Tenant, Issuer.Id, AdmissionActions.ModelCall),
            new(Tenant, Issuer.Id, AdmissionActions.RecordStep),
            new(Tenant, Issuer.Id, AdmissionActions.CompleteExecution),
            new(Tenant, summarizer, AdmissionActions.ModelCall),
            new(Tenant, summarizer, AdmissionActions.PublishArtifact),
        };
        var autonomy = new List<AutonomyConstraint>
        {
            new(summarizer, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
            new(summarizer, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
        };
        var catalog = new AdmissionCatalog([Issuer.Id, summarizer], grants, autonomy);
        var gateway = new RecordedInferenceGateway(responses);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, catalog), gateway);
        return (new AgentOsWorkExecutor(runner, Tenant, Issuer, mapping ?? Mapping), store, gateway);
    }

    [Fact]
    public async Task ReadyWorkRunsThroughAgentOsAndIsReportedCompleted()
    {
        var (executor, store, gateway) = Build(new() { ["pinned-1"] = "- one\n- two\n- three" });
        var work = Work();
        var progress = new WorkProgress();

        var outcome = await executor.ExecuteAsync(work, progress, CancellationToken.None);

        Assert.Equal(WorkResult.Completed, outcome.Result);
        Assert.Contains("W-1", outcome.Reason, StringComparison.Ordinal);
        Assert.Equal(1, gateway.CallCount);
        // The description is what the model is given; the title is the instruction.
        Assert.Equal(work.Description, gateway.LastRequest!.InputText);
        Assert.Equal(work.Title, gateway.LastRequest.Instruction);
        Assert.Equal("- one\n- two\n- three", Assert.Single((await store.FindExecutionAsync(AgentOsWorkExecutor.ExecutionFor(work)))!.Artifacts).Content);
        Assert.Contains("W-1", progress.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARetryOfTheSameWorkItemResumesTheExecutionAndDoesNotCallTheModelAgain()
    {
        var (executor, _, gateway) = Build(new() { ["pinned-1"] = "done" });
        var work = Work();

        await executor.ExecuteAsync(work, new WorkProgress(), CancellationToken.None);
        var again = await executor.ExecuteAsync(work, new WorkProgress(), CancellationToken.None);

        Assert.Equal(WorkResult.Completed, again.Result);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal(AgentOsWorkExecutor.ExecutionFor(work), AgentOsWorkExecutor.ExecutionFor(work));
        Assert.NotEqual(AgentOsWorkExecutor.ExecutionFor(work), AgentOsWorkExecutor.ExecutionFor(Work()));
    }

    [Fact]
    public async Task AModelCallThatDoesNotReturnGivesTheWorkBackSoAnotherAgentCanTryAgain()
    {
        // No recorded response for the pinned offering, so the model call fails.
        var (executor, _, _) = Build([]);

        var outcome = await executor.ExecuteAsync(Work(), new WorkProgress(), CancellationToken.None);

        Assert.Equal(WorkResult.GiveBack, outcome.Result);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Reason));
    }

    [Fact]
    public async Task AModelCallThatKeepsFailingIsReportedFailedInsteadOfBeingPassedAroundForever()
    {
        // Each agent that takes the item back resumes the same execution, so the failed attempts add up.
        var (executor, _, _) = Build([]);
        var work = Work();

        var first = await executor.ExecuteAsync(work, new WorkProgress(), CancellationToken.None);
        var second = await executor.ExecuteAsync(work, new WorkProgress(), CancellationToken.None);
        var third = await executor.ExecuteAsync(work, new WorkProgress(), CancellationToken.None);

        Assert.Equal(WorkResult.GiveBack, first.Result);
        Assert.Equal(WorkResult.GiveBack, second.Result);
        Assert.Equal(WorkResult.Failed, third.Result);
        Assert.Contains("failed 3 times", third.Reason);
    }

    [Fact]
    public async Task WorkThatGovernanceRefusesIsReportedFailedNotRetriedForever()
    {
        // The assignee is not a principal AgentOS knows, so admission refuses the step.
        var (executor, _, gateway) = Build(
            new() { ["pinned-1"] = "x" },
            new DevWeaveWorkMapping("SummarizeOnce", "Stranger", "text", "pinned-1"));

        var outcome = await executor.ExecuteAsync(Work(), new WorkProgress(), CancellationToken.None);

        Assert.Equal(WorkResult.Failed, outcome.Result);
        Assert.Contains("refused", outcome.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, gateway.CallCount);
    }

    [Fact]
    public async Task AnEmptyDescriptionFallsBackToTheTitleAsInput()
    {
        var (executor, _, gateway) = Build(new() { ["pinned-1"] = "ok" });
        var work = Work(description: "  ");

        var outcome = await executor.ExecuteAsync(work, new WorkProgress(), CancellationToken.None);

        Assert.Equal(WorkResult.Completed, outcome.Result);
        Assert.Equal(work.Title, gateway.LastRequest!.InputText);
    }
}
