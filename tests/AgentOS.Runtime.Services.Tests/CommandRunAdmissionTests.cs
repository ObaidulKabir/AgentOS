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

    private static string SampleApp(string coderAutonomy, string pattern = "^[A-Za-z0-9_.=&|~]{1,100}$", string policy = "") => $$"""
        module sandbox_admit

        capability Work(prompt: Text) -> Text { effects none }

        workspace Repo {
          source folder "./repo"
          limits { memory 4 GB, disk 10 GB, files 10000 }
        }

        command Test in Repo {
          run ["dotnet", "test", "--no-restore", "--filter", filter]
          parameter filter: Text matching "{{pattern}}"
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
          {{policy}}
          objective Main achievement {
            work code = Work(prompt) by Coder
          }
        }
        """;

    private static async Task<(AdmissionPipeline Pipeline, InMemoryExecutionStore Store, ExecutionId ExecutionId, long Revision)> StartOpenStepAsync(
        string coderAutonomy, AccessRegistry? access = null, string? pattern = null, string policy = "")
    {
        var compiled = Deployment.Compile(pattern is null ? SampleApp(coderAutonomy, policy: policy) : SampleApp(coderAutonomy, pattern, policy), Tenant, Host, [Caller.Id]);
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
        Assert.Equal(VerbEnforcement.NotYet, read.Enforcement);

        var write = AutonomyActions.Resolve("write Repo");
        Assert.Equal(AdmissionActions.WriteWorkspace("Repo"), write.Key);
        Assert.Equal(VerbEnforcement.NotYet, write.Enforcement);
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

    private static RunCommandPayload RunTest(string filter) => new("code", "Test", new Dictionary<string, string> { ["filter"] = filter });

    [Theory]
    [InlineData("[a-z]+", "ok; rm -rf /")]
    [InlineData("^[a-z]+$", "ok\n")]
    [InlineData("^ok|no$", "ok; rm -rf /")]
    public async Task APatternMustMatchTheWholeValue(string pattern, string value)
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Test", pattern: pattern);
        var refused = await pipeline.SubmitAsync(Envelope(execId, "partial", CommandTypes.RunCommand, rev, Coder, RunTest(value)));
        Assert.False(refused.Accepted);
        Assert.Equal("command-parameter-pattern", refused.Rule);

        var whole = await pipeline.SubmitAsync(Envelope(execId, "whole", CommandTypes.RunCommand, refused.State!.Revision, Coder, RunTest("ok")));
        Assert.True(whole.Accepted);
    }

    [Theory]
    [InlineData(CommandOrigin.System)]
    [InlineData(CommandOrigin.Human)]
    public async Task ACommandIsCheckedWhateverItsOrigin(CommandOrigin origin)
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("allow run Test");
        var sender = new Principal(Coder.Id, origin);

        var undeclared = await pipeline.SubmitAsync(Envelope(execId, "undeclared", CommandTypes.RunCommand, rev, sender, new RunCommandPayload("code", "rm_rf")));
        Assert.Equal("command-undeclared", undeclared.Rule);
        var unallowed = await pipeline.SubmitAsync(Envelope(execId, "unallowed", CommandTypes.RunCommand, undeclared.State!.Revision, sender, new RunCommandPayload("code", "Build")));
        Assert.Equal("default-deny", unallowed.Rule);
        var badValue = await pipeline.SubmitAsync(Envelope(execId, "bad", CommandTypes.RunCommand, unallowed.State!.Revision, sender, RunTest("x; rm -rf /")));
        Assert.Equal("command-parameter-pattern", badValue.Rule);
        Assert.DoesNotContain(await pipeline.ExecutionEventsAsync(execId), e => e.Type == EventTypes.CommandRunRequested);
    }

    [Fact]
    public async Task NobodyIsAskedToApproveACommandWithABadParameter()
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync("require approval for run Test by role reviewer");
        var refused = await pipeline.SubmitAsync(Envelope(execId, "bad", CommandTypes.RunCommand, rev, Coder, RunTest("x; rm -rf /")));
        Assert.Equal("command-parameter-pattern", refused.Rule);
        Assert.Empty(refused.State!.Approvals ?? []);
    }

    [Theory]
    [InlineData("require approval run by role reviewer within 30m", "", 30)]
    [InlineData("require approval run by role reviewer within 30m\n require approval run Build by role reviewer within 2h", "", 30)]
    [InlineData("allow run Build", "policy Safe { require approval run by role reviewer within 30m }", 30)]
    [InlineData("allow run Build", "policy Safe { require approval run Build by role reviewer within 45m }", 45)]
    public async Task AnApprovalKeepsTheRoleAndDeadlineOfItsRule(string autonomy, string policy, int minutes)
    {
        var (pipeline, _, execId, rev) = await StartOpenStepAsync(autonomy, policy: policy);
        var before = DateTimeOffset.UtcNow;
        var parked = await pipeline.SubmitAsync(Envelope(execId, "park", CommandTypes.RunCommand, rev, Coder, new RunCommandPayload("code", "Build")));
        var approval = Assert.Single(parked.State!.Approvals!);
        Assert.Equal("reviewer", approval.Role);
        Assert.InRange(approval.Deadline!.Value, before.AddMinutes(minutes).AddSeconds(-1), DateTimeOffset.UtcNow.AddMinutes(minutes).AddSeconds(1));
    }

    [Fact]
    public void AReadOrWriteRuleSaysThatItIsNotEnforcedYet()
    {
        var compiled = Deployment.Compile(SampleApp("allow run Test\n deny write Repo"), Tenant, Host, [Caller.Id]);
        Assert.Contains(compiled.Deployment!.Warnings, w => w.Contains("'deny write Repo'", StringComparison.Ordinal) && w.Contains("not enforced yet", StringComparison.Ordinal));
    }

    [Fact]
    public void ATraitThatDeniesMessagesIsNotWidenedByOneRecipient()
    {
        var compiled = Deployment.Compile("trait Quiet { autonomy { deny message } }".Insert(0, SampleApp("allow run Test\n allow message Helper")
            .Replace("agent Coder {", "agent Coder with Quiet {", StringComparison.Ordinal) + "\n"), Tenant, Host, [Caller.Id]);
        Assert.True(compiled.Deployment is null || compiled.Deployment.Catalog.AutonomyFor(Coder.Id, AdmissionActions.MessageTo("Helper")) != AutonomyDecision.Allow);
    }
}
