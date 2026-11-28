using AgentOS.Abstractions;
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
        var (runner, store) = Runner(gateway);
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
            new[] { EventTypes.ExecutionStarted, EventTypes.ArtifactPublished },
            store.ExecutionEvents(executionId).Select(e => e.Type).ToArray());
    }

    [Fact]
    public void AnUnpinnedOfferingDoesNotPublish()
    {
        var declared = Compile();
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string>
        {
            ["pinned-1"] = "a short summary",
        });
        var (runner, store) = Runner(gateway);
        var executionId = new ExecutionId("exec-miss");

        var result = runner.Run(Tenant, Issuer, executionId, new CorrelationId("corr"), Step(declared, "hello", "other-model"));

        Assert.False(result.Completed);
        Assert.Null(result.Publish);
        Assert.Empty(store.FindExecution(executionId)!.Artifacts);
        Assert.Equal(1, gateway.CallCount);
        Assert.Equal(new[] { EventTypes.ExecutionStarted }, store.ExecutionEvents(executionId).Select(e => e.Type).ToArray());
    }

    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Issuer = new(new PrincipalId("aos-local"), CommandOrigin.System);

    private static (LocalWorkRunner Runner, InMemoryExecutionStore Store) Runner(RecordedInferenceGateway gateway)
    {
        var store = new InMemoryExecutionStore();
        var catalog = new AdmissionCatalog(
            [Issuer.Id],
            [
                new Grant(Tenant, Issuer.Id, AdmissionActions.StartExecution),
                new Grant(Tenant, Issuer.Id, AdmissionActions.PublishArtifact),
            ]);
        var runner = new LocalWorkRunner(new AdmissionPipeline(store, catalog), gateway);
        return (runner, store);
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
