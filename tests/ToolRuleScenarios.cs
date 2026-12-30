using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// What admission decides for one named tool (ADR-0064, points 1, 3 and 7). Every command is sent straight to admission, so no runner can
/// hide a missing check. Each store runs all of it.
/// </summary>
public abstract class ToolRuleScenarios
{
    private const string Call = "tool:1:a";
    private static readonly TenantId Acme = new("acme");
    private static readonly ExecutionId Execution = new("exec-tool-rules");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly Principal Clerk = new(new PrincipalId("Clerk"), CommandOrigin.Agent);
    private static readonly Principal Alice = new(new PrincipalId("alice"), CommandOrigin.Human);

    private readonly Clock _clock = new();
    private int _key;

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    /// <summary>The rule for every tool, the rule for Refund, then what happens to a call of Refund and to a call of Search.</summary>
    public static TheoryData<AutonomyVerdict?, AutonomyVerdict?, string, string> Rules => new()
    {
        { null, null, "default-deny", "default-deny" },
        { null, AutonomyVerdict.Allow, "applied", "default-deny" },
        { null, AutonomyVerdict.RequireApproval, "require-approval", "default-deny" },
        { null, AutonomyVerdict.Deny, "autonomy-deny", "default-deny" },
        { AutonomyVerdict.Allow, null, "applied", "applied" },
        { AutonomyVerdict.Allow, AutonomyVerdict.Allow, "applied", "applied" },
        { AutonomyVerdict.Allow, AutonomyVerdict.RequireApproval, "require-approval", "applied" },
        { AutonomyVerdict.Allow, AutonomyVerdict.Deny, "autonomy-deny", "applied" },
        { AutonomyVerdict.RequireApproval, null, "require-approval", "require-approval" },
        { AutonomyVerdict.RequireApproval, AutonomyVerdict.Allow, "require-approval", "require-approval" },
        { AutonomyVerdict.RequireApproval, AutonomyVerdict.Deny, "autonomy-deny", "require-approval" },
        { AutonomyVerdict.Deny, null, "autonomy-deny", "autonomy-deny" },
        { AutonomyVerdict.Deny, AutonomyVerdict.Allow, "autonomy-deny", "autonomy-deny" },
        { AutonomyVerdict.Deny, AutonomyVerdict.RequireApproval, "autonomy-deny", "autonomy-deny" },
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public async Task TheStrictestOfTheRulesForAToolAndForEveryToolHolds(AutonomyVerdict? every, AutonomyVerdict? refund, string onRefund, string onSearch)
    {
        var pipeline = await Pipeline(autonomy: Autonomy((AdmissionActions.CapabilityInvoke, every), (AdmissionActions.InvokeTool("Refund"), refund)));
        await Start(pipeline);

        Assert.Equal(onRefund, await Decision(pipeline, "Refund", "tool:1:a"));
        Assert.Equal(onSearch, await Decision(pipeline, "Search", "tool:1:b"));

        // Only an admitted call is journaled, and nothing is sent without its journal entry.
        var state = await Current();
        Assert.Equal(onRefund == "applied", state.CapabilityCallOf("refund", "tool:1:a") is not null);
        Assert.Equal(onSearch == "applied", state.CapabilityCallOf("refund", "tool:1:b") is not null);
        Assert.Equal(new[] { onRefund, onSearch }.Count(rule => rule == "require-approval"), state.Approvals?.Count ?? 0);
    }

    [Theory]
    [InlineData(null, null, "applied", "applied")]
    [InlineData(null, AutonomyVerdict.Deny, "policy-deny", "applied")]
    [InlineData(null, AutonomyVerdict.RequireApproval, "require-approval", "applied")]
    [InlineData(AutonomyVerdict.Allow, AutonomyVerdict.Deny, "policy-deny", "applied")]
    [InlineData(AutonomyVerdict.Deny, AutonomyVerdict.Allow, "policy-deny", "policy-deny")]
    [InlineData(AutonomyVerdict.RequireApproval, AutonomyVerdict.Deny, "policy-deny", "require-approval")]
    public async Task ThePolicyOfTheApplicationIsReadTheSameWay(AutonomyVerdict? every, AutonomyVerdict? refund, string onRefund, string onSearch)
    {
        var policies = new[] { (AdmissionActions.CapabilityInvoke, every), (AdmissionActions.InvokeTool("Refund"), refund) }
            .Where(rule => rule.Item2 is not null).Select(rule => new PolicyConstraint(rule.Item1, rule.Item2!.Value, "manager"));
        var pipeline = await Pipeline(policies: policies);
        await Start(pipeline);

        Assert.Equal(onRefund, await Decision(pipeline, "Refund", "tool:1:a"));
        Assert.Equal(onSearch, await Decision(pipeline, "Search", "tool:1:b"));
    }

    [Fact]
    public async Task ARuleNamesExactlyOneTool()
    {
        var pipeline = await Pipeline(autonomy: Autonomy((AdmissionActions.CapabilityInvoke, AutonomyVerdict.Allow), (AdmissionActions.InvokeTool("Refund"), AutonomyVerdict.Deny)));
        await Start(pipeline);

        Assert.Equal("applied", await Decision(pipeline, "refund", "tool:1:a"));
        Assert.Equal("applied", await Decision(pipeline, "RefundAll", "tool:1:b"));
        Assert.Equal("autonomy-deny", await Decision(pipeline, "Refund", "tool:1:c"));
    }

    [Fact]
    public async Task TheRuleForTheToolNamesWhoApprovesAndTheShortestDeadlineOfThatRoleHolds()
    {
        var pipeline = await Pipeline(autonomy:
        [
            new(Clerk.Id, AdmissionActions.CapabilityInvoke, AutonomyVerdict.RequireApproval, Role: "clerk", ApprovalTimeout: TimeSpan.FromMinutes(1)),
            new(Clerk.Id, AdmissionActions.CapabilityInvoke, AutonomyVerdict.RequireApproval, Role: "manager", ApprovalTimeout: TimeSpan.FromMinutes(10)),
            new(Clerk.Id, AdmissionActions.InvokeTool("Refund"), AutonomyVerdict.RequireApproval, Role: "manager", ApprovalTimeout: TimeSpan.FromMinutes(30)),
        ]);
        await Start(pipeline);

        await Decision(pipeline, "Refund", Call);

        var approval = Assert.Single((await Current()).Approvals!);
        Assert.Equal(("manager", _clock.Now.AddMinutes(10)), (approval.Role, approval.Deadline));
    }

    [Fact]
    public async Task OnlyTheRuntimeRecordsAnAnswerAndTheRuleForTheToolDoesNotDecideWhetherItIsKept()
    {
        var pipeline = await Pipeline(autonomy: Autonomy((AdmissionActions.CapabilityInvoke, AutonomyVerdict.RequireApproval)));
        await Start(pipeline);
        Assert.Equal("require-approval", await Decision(pipeline, "Refund", Call));
        Assert.True((await Decide(pipeline, approved: true)).Accepted);
        Assert.NotNull((await Current()).CapabilityCallOf("refund", Call));

        var forged = await Send(pipeline, Clerk, new CompleteCapabilityInvocationPayload("refund", "Refund", Call, 200, "refunded"));
        Assert.Equal((false, AdmissionStage.Permission), (forged.Accepted, forged.DecidingStage));

        // It does not wait for a second approval.
        var recorded = await Send(pipeline, Host, new CompleteCapabilityInvocationPayload("refund", "Refund", Call, 200, "refunded"));
        Assert.True(recorded.Accepted, recorded.Message);
        Assert.Equal((200, "refunded"), ((await Current()).CapabilityCallOf("refund", Call)!.Status, (await Current()).CapabilityCallOf("refund", Call)!.Body));
    }

    [Fact]
    public async Task ARefusalIsRecordedOnceForACallThatWasNeverAdmittedAndIsMarkedAsNotSent()
    {
        var pipeline = await Pipeline(autonomy: Autonomy((AdmissionActions.InvokeTool("Refund"), AutonomyVerdict.Deny)));
        await Start(pipeline);
        Assert.Equal("autonomy-deny", await Decision(pipeline, "Refund", Call));

        Assert.Equal("tool-not-recorded", (await Send(pipeline, Host, new RecordToolAnswerPayload("refund", "Refund", Call, 200, "refunded"))).Rule);
        Assert.Equal(AdmissionStage.Permission, (await Send(pipeline, Clerk, new RecordToolAnswerPayload("refund", "Refund", Call, 403, "refused"))).DecidingStage);
        var told = await Send(pipeline, Host, new RecordToolAnswerPayload("refund", "Refund", Call, 403, "refused"));
        Assert.True(told.Accepted, told.Message);

        Assert.Equal(new CapabilityCallJournal("refund", "Refund", CapabilityEffects.NotSent, Call, 403, "refused"), (await Current()).CapabilityCallOf("refund", Call));
        Assert.Equal("tool-answer-exists", (await Send(pipeline, Host, new RecordToolAnswerPayload("refund", "Refund", Call, 403, "again"))).Rule);
        Assert.Equal("effect-class", (await Send(pipeline, Clerk, new InvokeCapabilityPayload("refund", "Refund", CapabilityEffects.NotSent, "tool:1:z"))).Rule);
    }

    [Fact]
    public async Task ARefusalCannotReplaceACallThatWaitsForAPersonOrThatOneApproved()
    {
        var pipeline = await Pipeline(autonomy: Autonomy((AdmissionActions.InvokeTool("Refund"), AutonomyVerdict.RequireApproval)));
        await Start(pipeline);
        await Decision(pipeline, "Refund", Call);

        Assert.Equal("tool-approval-open", (await Send(pipeline, Host, new RecordToolAnswerPayload("refund", "Refund", Call, 403, "refused"))).Rule);
        Assert.True((await Decide(pipeline, approved: true)).Accepted);
        Assert.False((await Send(pipeline, Host, new RecordToolAnswerPayload("refund", "Refund", Call, 403, "refused"))).Accepted);
        Assert.Null((await Current()).CapabilityCallOf("refund", Call)!.Status);
    }

    private static AutonomyConstraint[] Autonomy(params (string Key, AutonomyVerdict? Verdict)[] rules) =>
        rules.Where(rule => rule.Verdict is not null).Select(rule => new AutonomyConstraint(Clerk.Id, rule.Key, rule.Verdict!.Value, Role: "manager")).ToArray();

    private async Task<AdmissionPipeline> Pipeline(IEnumerable<AutonomyConstraint>? autonomy = null, IEnumerable<PolicyConstraint>? policies = null)
    {
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])], [new AccessPrincipal(Acme, Alice.Id, PrincipalKind.Human)],
            [new Grant(Acme, Alice.Id, AdmissionActions.DecideApproval)],
            [new RoleBinding(Acme, "RefundDesk", "manager", [Alice.Id], [])]), _clock.Now);
        return new AdmissionPipeline(Reopen(), new AdmissionCatalog(
            [Host.Id, Clerk.Id],
            [
                new Grant(Acme, Host.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Host.Id, AdmissionActions.RecordStep),
                new Grant(Acme, Clerk.Id, AdmissionActions.CapabilityInvoke),
            ],
            autonomy ?? [new AutonomyConstraint(Clerk.Id, AdmissionActions.CapabilityInvoke, AutonomyVerdict.Allow)],
            policies).WithAccess(registry), clock: _clock);
    }

    private async Task Start(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Command("start", null, Host, new StartExecutionPayload("RefundDesk", "Refund order 7.")));
        Assert.True(started.Accepted, started.Message);
        var opened = await Send(pipeline, Host, new BeginStepPayload("refund", 1, [], Clerk.Id.Value));
        Assert.True(opened.Accepted, opened.Message);
    }

    /// <summary>The rule that decided a call, as the agent asks for it.</summary>
    private async Task<string> Decision(AdmissionPipeline pipeline, string tool, string callKey)
    {
        var result = await Send(pipeline, Clerk, new InvokeCapabilityPayload("refund", tool, "write.external", callKey));
        Assert.Equal(result.Accepted, result.Rule == "applied");
        return result.Rule!;
    }

    private async Task<AdmissionResult> Decide(AdmissionPipeline pipeline, bool approved) =>
        await Send(pipeline, Alice, new DecideApprovalPayload(Assert.Single((await Current()).Approvals!).Id, approved));

    private async Task<AdmissionResult> Send(AdmissionPipeline pipeline, Principal issuer, CommandPayload payload) =>
        await pipeline.SubmitAsync(Command($"{payload.GetType().Name}-{++_key}", (await Current()).Revision, issuer, payload));

    private async Task<ExecutionState> Current() => (await Reopen().FindExecutionAsync(Execution))!;

    private static CommandEnvelope Command(string key, long? revision, Principal issuer, CommandPayload payload) =>
        new(new CommandId("cmd-" + key), key, payload.GetType().Name[..^"Payload".Length], 1, new SubjectRef(SubjectKinds.Execution, Execution.Value),
            revision, issuer, Acme, Execution, new CorrelationId("corr-1"), null, payload);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; } = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
