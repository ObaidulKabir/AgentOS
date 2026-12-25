using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Xunit;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// Admission tests for declared commands and action keys (ADR-0058, decisions 4 and 5; AOS-REQ-ISOLATED-COMMANDS AC-2).
/// </summary>
public class CommandRunAdmissionTests
{
    private static readonly TenantId Tenant = new("tenant-sandbox");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Caller = new(new PrincipalId("alice"), CommandOrigin.Human);
    private static readonly Principal Coder = new(new PrincipalId("Coder"), CommandOrigin.Agent);

    private static string SampleApp(string coderAutonomy) => $$"""
        module sandbox_admit

        capability Work(prompt: Text) -> Text { effects none }

        workspace Repo {
          source folder "./repo"
          limits { memory 4 GB, disk 10 GB, files 10000 }
        }

        command Test in Repo {
          run ["dotnet", "test", "--no-restore", "--filter", filter]
          parameter filter: Text matching "^[A-Za-z0-9_.=&|~]{1,100}$"
          timeout 5 minutes
          limits { cpu 2, memory 2 GB, output 64 KB }
        }

        command Build in Repo {
          run ["dotnet", "build", "--no-restore"]
          timeout 5 minutes
        }

        agent Coder {
          role "Developer"
          provides Work
          autonomy {
            {{coderAutonomy}}
          }
        }

        application CodingApp {
          input prompt: Text
          requires role reviewer
          objective Main achievement {
            work code = Work(prompt) by Coder
          }
        }
        """;

    private static async Task<(AdmissionPipeline Pipeline, InMemoryExecutionStore Store, ExecutionId ExecutionId, long Revision)> StartOpenStepAsync(
        string coderAutonomy, AccessRegistry? access = null)
    {
        var compiled = Deployment.Compile(SampleApp(coderAutonomy), Tenant, Host, [Caller.Id]);
        Assert.Null(compiled.Error);
        var catalog = access is null ? compiled.Deployment!.Catalog : compiled.Deployment!.Catalog.WithAccess(access);
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, catalog);
        var execId = new ExecutionId("exec-cmd-1");

        var start = await pipeline.SubmitAsync(Envelope(execId, "start", CommandTypes.StartExecution, null, Caller,
            new StartExecutionPayload("CodingApp", "fix tests")));
        Assert.True(start.Accepted);

        var begin = await pipeline.SubmitAsync(Envelope(execId, "begin", CommandTypes.BeginStep, start.State!.Revision, Host,
            new BeginStepPayload("code", 1, Agent: "Coder")));
        Assert.True(begin.Accepted);

        return (pipeline, store, execId, begin.State!.Revision);
    }

    private static CommandEnvelope Envelope(
        ExecutionId execId, string key, string type, long? expectedRev, Principal issuer, CommandPayload payload) =>
        new(
            new CommandId($"cmd-{key}"),
            key,
            type,
            1,
            new SubjectRef(SubjectKinds.Execution, execId.Value),
            expectedRev,
            issuer,
            Tenant,
            execId,
            new CorrelationId("corr-1"),
            null,
            payload);

    [Fact]
    public void ActionVocabularyResolvesRunReadAndWriteVerbs()
    {
        var run = AutonomyActions.Resolve("run Test");
        Assert.Equal(AdmissionActions.RunCommand("Test"), run.Key);
        Assert.Equal(VerbEnforcement.Admission, run.Enforcement);

        var read = AutonomyActions.Resolve("read Repo");
        Assert.Equal(AdmissionActions.ReadWorkspace("Repo"), read.Key);
        Assert.Equal(VerbEnforcement.Admission, read.Enforcement);

        var write = AutonomyActions.Resolve("write Repo");
        Assert.Equal(AdmissionActions.WriteWorkspace("Repo"), write.Key);
        Assert.Equal(VerbEnforcement.Admission, write.Enforcement);
    }

    [Fact]
    public async Task UndeclaredCommandIsRefusedAtAdmissionWithTraceAndRejectionEvent()
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Test");

        var result = await pipeline.SubmitAsync(Envelope(execId, "run-undeclared", CommandTypes.RunCommand, rev, Coder,
            new RunCommandPayload("code", "rm_rf")));

        Assert.False(result.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, result.DecidingStage);
        Assert.Equal("command-undeclared", result.Rule);
        Assert.Contains(result.Trace, t => t.Stage == AdmissionStage.Autonomy && t.Rule == "command-undeclared" && t.Outcome == StageOutcome.Rejected);

        var events = await pipeline.ExecutionEventsAsync(execId);
        Assert.Contains(events, e => e.Type == EventTypes.CommandRejected && e.PayloadJson.Contains("command-undeclared", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.Type == EventTypes.CommandRunRequested);
    }

    [Fact]
    public async Task AgentWithoutAllowRuleForDeclaredCommandIsRefusedAtAdmission()
    {
        // Coder is allowed to run Build, NOT Test.
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Build");

        var result = await pipeline.SubmitAsync(Envelope(execId, "run-unallowed", CommandTypes.RunCommand, rev, Coder,
            new RunCommandPayload("code", "Test", new Dictionary<string, string> { ["filter"] = "MyTests" })));

        Assert.False(result.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, result.DecidingStage);
        Assert.Equal("default-deny", result.Rule);
        Assert.Contains(result.Trace, t => t.Stage == AdmissionStage.Autonomy && t.Rule == "default-deny" && t.Outcome == StageOutcome.Rejected);

        var events = await pipeline.ExecutionEventsAsync(execId);
        Assert.Contains(events, e => e.Type == EventTypes.CommandRejected && e.PayloadJson.Contains("default-deny", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.Type == EventTypes.CommandRunRequested);
    }

    [Fact]
    public async Task ParameterFailingPatternIsRefusedAtAdmissionWithTrace()
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Test");

        var result = await pipeline.SubmitAsync(Envelope(execId, "run-bad-param", CommandTypes.RunCommand, rev, Coder,
            new RunCommandPayload("code", "Test", new Dictionary<string, string> { ["filter"] = "MyTests; rm -rf /" })));

        Assert.False(result.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, result.DecidingStage);
        Assert.Equal("command-parameter-pattern", result.Rule);
        Assert.Contains(result.Trace, t => t.Stage == AdmissionStage.Autonomy && t.Rule == "command-parameter-pattern" && t.Outcome == StageOutcome.Rejected);

        var events = await pipeline.ExecutionEventsAsync(execId);
        Assert.DoesNotContain(events, e => e.Type == EventTypes.CommandRunRequested);
    }

    [Fact]
    public async Task MissingOrUnknownParameterIsRefusedAtAdmission()
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Test");

        var missing = await pipeline.SubmitAsync(Envelope(execId, "run-missing", CommandTypes.RunCommand, rev, Coder,
            new RunCommandPayload("code", "Test")));
        Assert.False(missing.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, missing.DecidingStage);
        Assert.Equal("command-parameter-missing", missing.Rule);

        var unknown = await pipeline.SubmitAsync(Envelope(execId, "run-unknown", CommandTypes.RunCommand, missing.State!.Revision, Coder,
            new RunCommandPayload("code", "Test", new Dictionary<string, string> { ["filter"] = "Unit", ["extra"] = "bad" })));
        Assert.False(unknown.Accepted);
        Assert.Equal(AdmissionStage.Autonomy, unknown.DecidingStage);
        Assert.Equal("command-parameter-unknown", unknown.Rule);
    }

    [Fact]
    public async Task DeclaredCommandWithAllowRuleAndMatchingParametersIsAdmitted()
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Test");

        var result = await pipeline.SubmitAsync(Envelope(execId, "run-ok", CommandTypes.RunCommand, rev, Coder,
            new RunCommandPayload("code", "Test", new Dictionary<string, string> { ["filter"] = "FullyQualifiedName~Unit" })));

        Assert.True(result.Accepted);
        Assert.Equal(AdmissionStage.Apply, result.DecidingStage);

        var events = await pipeline.ExecutionEventsAsync(execId);
        Assert.Contains(events, e => e.Type == EventTypes.CommandRunRequested && e.PayloadJson.Contains("\"commandName\":\"Test\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RequireApprovalOnRunParksCommandUntilApproved()
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("require approval for run Build by role reviewer");

        var parked = await pipeline.SubmitAsync(Envelope(execId, "run-parked", CommandTypes.RunCommand, rev, Coder,
            new RunCommandPayload("code", "Build")));

        Assert.False(parked.Accepted);
        Assert.Equal(AdmissionStage.ApprovalRouting, parked.DecidingStage);
        Assert.Equal("require-approval", parked.Rule);
        Assert.Equal("approval-required", parked.RejectionCode);
        Assert.NotNull(parked.State?.Approvals);
        var approval = Assert.Single(parked.State!.Approvals!);
        Assert.Equal("reviewer", approval.Role);
    }
}
