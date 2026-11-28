using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using AgentOS.Runtime.Services;

namespace AgentOS.Runtime.Services.Tests;

public class LocalWorkRunnerTests
{
    private const string Source = """
        module demo.summarize

        capability Summarize(text: Text) -> Text {
          effects none
        }

        agent Summarizer {
          role "You summarize the input."
          provides Summarize
        }

        application SummarizeOnce {
          input text: Text

          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
            outcome summary = summarize.output
          }
        }
        """;

    [Fact]
    public void ADeclaredWorkItemRunsOnceAndPublishesTheRecordedResponse()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string>
        {
            ["pinned-1"] = "a short summary",
        });
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-summarize");
        var step = Step(declared, "hello world", "pinned-1");

        var first = runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step);
        var second = runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.True(first.Completed, first.Failure);
        Assert.Equal("a short summary", Assert.Single(first.Publish!.State!.Artifacts).Content);
        Assert.Equal("pinned-1", first.Inference!.OfferingId);
        Assert.Equal("hello world", gateway.LastRequest!.InputText);
        Assert.Equal(declared.Instruction, gateway.LastRequest.Instruction);
        Assert.True(second.Completed, second.Failure);
        Assert.Null(second.Publish);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal(
            new[]
            {
                EventTypes.ExecutionStarted,
                EventTypes.StepStarted,
                EventTypes.ModelCallIntentRecorded,
                EventTypes.ModelCallCompleted,
                EventTypes.ArtifactPublished,
                EventTypes.StepCompleted,
            },
            store.ExecutionEvents(executionId).Select(e => e.Type).ToArray());
        Assert.Equal("completed", store.FindExecution(executionId)!.Steps.Single().Outcome);
    }

    [Fact]
    public void ACrashAfterTheCallReusesTheGatewayResult()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        gateway.AfterRecord = _ => throw new InferenceException("killed after the call");
        var (runner, store, pipeline) = Runner(gateway);
        var executionId = new ExecutionId("exec-crash-call");
        var step = Step(declared, "hello", "pinned-1");

        var killed = runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step);
        gateway.AfterRecord = null;
        var resumed = new LocalWorkRunner(pipeline, gateway).Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.False(killed.Completed);
        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal("a short summary", Assert.Single(store.FindExecution(executionId)!.Artifacts).Content);
    }

    [Fact]
    public void ACrashAfterTheJournaledResponseDoesNotCallAgain()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        var (runner, store, pipeline) = Runner(gateway);
        runner.BeforePublish = () => throw new InvalidOperationException("killed before publish");
        var executionId = new ExecutionId("exec-crash-journal");
        var step = Step(declared, "hello", "pinned-1");

        Assert.Throws<InvalidOperationException>(() => runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step));
        var resumed = new LocalWorkRunner(pipeline, gateway).Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal("a short summary", Assert.Single(store.FindExecution(executionId)!.Artifacts).Content);
        Assert.Equal("a short summary", store.FindExecution(executionId)!.ModelCalls.Single().Content);
    }

    [Fact]
    public void AnUnpinnedOfferingDoesNotPublish()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string>
        {
            ["pinned-1"] = "a short summary",
        });
        var (runner, store, _) = Runner(gateway);
        var executionId = new ExecutionId("exec-miss");

        var result = runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), Step(declared, "hello", "other-model"));

        Assert.False(result.Completed);
        Assert.Null(result.Publish);
        Assert.Empty(store.FindExecution(executionId)!.Artifacts);
        Assert.Equal(0, gateway.CallCount);
        Assert.Equal(
            new[] { EventTypes.ExecutionStarted, EventTypes.StepStarted, EventTypes.ModelCallIntentRecorded },
            store.ExecutionEvents(executionId).Select(e => e.Type).ToArray());
        Assert.Null(store.FindExecution(executionId)!.Steps.Single().Outcome);
    }

    [Fact]
    public void ACrashAfterPublishCompletesTheSameStep()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" });
        var (runner, store, pipeline) = Runner(gateway);
        runner.BeforeStepComplete = () => throw new InvalidOperationException("killed before the step completed");
        var executionId = new ExecutionId("exec-crash-step");
        var step = Step(declared, "hello", "pinned-1");

        Assert.Throws<InvalidOperationException>(() => runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step));
        var open = store.FindExecution(executionId);
        Assert.NotNull(open);
        Assert.Single(open.Artifacts);
        Assert.Null(Assert.Single(open.Steps).Outcome);

        var resumed = new LocalWorkRunner(pipeline, gateway).Run(Tenant, Issuer, executionId, new CorrelationId("corr"), step);

        Assert.True(resumed.Completed, resumed.Failure);
        Assert.Null(resumed.Publish);
        Assert.Equal(1, gateway.CallCount);
        var closed = store.FindExecution(executionId);
        Assert.NotNull(closed);
        Assert.Single(closed.Artifacts);
        Assert.Equal("completed", Assert.Single(closed.Steps).Outcome);
        Assert.Equal(6, store.ExecutionEvents(executionId).Count);
    }

    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Issuer = new(new PrincipalId("aos-local"), CommandOrigin.System);

    private static (LocalWorkRunner Runner, InMemoryExecutionStore Store, AdmissionPipeline Pipeline) Runner(RecordedInferenceGateway gateway)
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Issuer.Id],
            [
                new Grant(Tenant, Issuer.Id, AdmissionActions.StartExecution),
                new Grant(Tenant, Issuer.Id, AdmissionActions.PublishArtifact),
                new Grant(Tenant, Issuer.Id, AdmissionActions.ModelCall),
                new Grant(Tenant, Issuer.Id, AdmissionActions.RecordStep),
            ]);
        var pipeline = new AdmissionPipeline(store, catalog);
        var runner = new LocalWorkRunner(pipeline, gateway);
        return (runner, store, pipeline);
    }

    private static WorkStep Step(DeclaredWorkItem declared, string input, string offering) =>
        new(declared.ApplicationName, declared.WorkItemName, declared.Assignee, declared.Instruction, input, declared.ArtifactType, offering);

    private static DeclaredWorkItem Compile()
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(Source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.ToString())));
        var work = DeclaredWork.FirstAchievement(Lowering.Lower(module, checker.Binder));
        Assert.NotNull(work);
        return work;
    }
}
