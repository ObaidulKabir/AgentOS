using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>
/// Parking a command that requires approval and deciding it with an admitted <c>DecideApproval</c> that re-admits it
/// from the permission stage (ADR-0056, decisions 1 to 5; DevWeave AOS-W-APPROVAL-PARKING).
/// </summary>
public class ApprovalParkingTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly Principal Helper = new(new PrincipalId("Helper"), CommandOrigin.Agent);
    private static readonly Principal Alice = new(new PrincipalId("alice"), CommandOrigin.Human);
    private static readonly Principal Bob = new(new PrincipalId("bob"), CommandOrigin.Human);
    private static readonly Principal Carol = new(new PrincipalId("carol"), CommandOrigin.Human);
    private static readonly ExecutionId Execution = new("exec-approval");
    private const string App = "CodeHelper";

    [Fact]
    public async Task RequireApprovalParksCommandWithoutEffectOrBudgetReservationAndOtherWorkContinues()
    {
        var (pipeline, store) = await SetupAsync(
            autonomy:
            [
                new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.RequireApproval, Role: "reviewer"),
                new AutonomyConstraint(Helper.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
            ],
            moneyLimit: 0.50m);

        var started = await pipeline.SubmitAsync(Cmd("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload(App, "Fix bug")));
        Assert.True(started.Accepted, started.Message);

        var parkedCall = Cmd("call-a", started.State!.Revision, CommandTypes.BeginModelCall, Writer,
            new BeginModelCallPayload("draft-a", "offering-1", "k-a", ReserveUsd: 0.40m));
        var parked = await pipeline.SubmitAsync(parkedCall);

        // AC-1: nothing takes effect, nothing is reserved, and an approval naming rule and role is recorded.
        Assert.False(parked.Accepted);
        Assert.Equal(AdmissionStage.ApprovalRouting, parked.DecidingStage);
        Assert.Equal("require-approval", parked.Rule);
        Assert.Equal("approval-required", parked.RejectionCode);
        Assert.Empty(parked.State!.ModelCalls);
        Assert.Equal(0m, parked.State.MoneyCommitted());

        var approval = Assert.Single(parked.State.Approvals!);
        Assert.Equal("approval-1", approval.Id);
        Assert.Equal("Autonomy", approval.Stage);
        Assert.Equal("require-approval", approval.Rule);
        Assert.Equal("reviewer", approval.Role);
        Assert.Equal(ApprovalHash.Of(parkedCall), approval.CommandHash);
        Assert.Equal(ApprovalStatus.Pending, approval.Status);

        var requestedEvent = (await store.ExecutionEventsAsync(Execution)).Single(e => e.Type == EventTypes.ApprovalRequested);
        Assert.Contains("\"approvalId\":\"approval-1\"", requestedEvent.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("\"role\":\"reviewer\"", requestedEvent.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("\"rule\":\"require-approval\"", requestedEvent.PayloadJson, StringComparison.Ordinal);

        // AC-1: only the issuing step waits; another open work item goes on.
        var otherPublish = await pipeline.SubmitAsync(Cmd("pub-b", parked.State.Revision, CommandTypes.PublishArtifact, Helper,
            new PublishArtifactPayload("draft-b", "text", "offering-1", "Independent work done.")));
        Assert.True(otherPublish.Accepted, otherPublish.Message);
        Assert.Single(otherPublish.State!.Artifacts);
    }

    [Fact]
    public async Task ApprovingReAdmitsStoredCommandFromPermissionStageForThatHashOnly()
    {
        var (pipeline, store) = await SetupAsync(
            autonomy: [new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow)],
            policies: [new PolicyConstraint(AdmissionActions.PublishArtifact, AutonomyVerdict.RequireApproval, Role: "reviewer")]);

        var started = await pipeline.SubmitAsync(Cmd("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload(App, "Ship change")));
        var parked = await pipeline.SubmitAsync(Cmd("pub-1", started.State!.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("compose", "text", "offering-1", "Release notes v1")));
        Assert.False(parked.Accepted);
        var approval = Assert.Single(parked.State!.Approvals!);
        Assert.Equal("Policy", approval.Stage);

        // AC-2: Alice holds 'reviewer', approves, and the stored command is re-admitted from stage 4 and takes effect.
        var decided = await pipeline.SubmitAsync(Cmd("decide-1", parked.State.Revision, CommandTypes.DecideApproval, Alice,
            new DecideApprovalPayload(approval.Id, Approved: true, Reason: "Reviewed and approved.")));
        Assert.True(decided.Accepted, decided.Message);
        var updatedApproval = Assert.Single(decided.State!.Approvals!);
        Assert.Equal(ApprovalStatus.Approved, updatedApproval.Status);
        Assert.Equal("alice", updatedApproval.Decider);
        Assert.True(updatedApproval.Used);

        var published = Assert.Single(decided.State.Artifacts);
        Assert.Equal("Release notes v1", published.Content);

        var events = await store.ExecutionEventsAsync(Execution);
        Assert.Contains(events, e => e.Type == EventTypes.ApprovalDecided);
        Assert.Contains(events, e => e.Type == EventTypes.ArtifactPublished);

        // A later similar command is NOT covered by the first approval: it is parked again.
        var secondParked = await pipeline.SubmitAsync(Cmd("pub-2", decided.State.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("compose", "text", "offering-1", "Release notes v2", Version: 2)));
        Assert.False(secondParked.Accepted);
        Assert.Equal("require-approval", secondParked.Rule);
        Assert.Equal(2, secondParked.State!.Approvals!.Count);
    }

    [Fact]
    public async Task ApprovedCommandIsRefusedOnReCheckWhenBudgetWasExhaustedWhileParked()
    {
        var (pipeline, store) = await SetupAsync(
            autonomy:
            [
                new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.RequireApproval, Role: "reviewer"),
                new AutonomyConstraint(Helper.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
            ],
            moneyLimit: 0.50m);

        var started = await pipeline.SubmitAsync(Cmd("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload(App, "Check budget")));
        var parked = await pipeline.SubmitAsync(Cmd("call-a", started.State!.Revision, CommandTypes.BeginModelCall, Writer,
            new BeginModelCallPayload("draft-a", "offering-1", "k-a", ReserveUsd: 0.40m)));
        Assert.False(parked.Accepted);
        Assert.Equal(0m, parked.State!.MoneyCommitted());

        // While draft-a is parked, Helper spends 0.30m of the 0.50m budget.
        var helperCall = await pipeline.SubmitAsync(Cmd("call-b", parked.State.Revision, CommandTypes.BeginModelCall, Helper,
            new BeginModelCallPayload("draft-b", "offering-1", "k-b", ReserveUsd: 0.30m)));
        Assert.True(helperCall.Accepted, helperCall.Message);
        Assert.Equal(0.30m, helperCall.State!.MoneyCommitted());

        // AC-2: Alice approves approval-1, but re-admission checks budget (0.30 + 0.40 > 0.50) and refuses it as usual.
        var decided = await pipeline.SubmitAsync(Cmd("decide-budget", helperCall.State.Revision, CommandTypes.DecideApproval, Alice,
            new DecideApprovalPayload("approval-1", Approved: true)));
        Assert.True(decided.Accepted, decided.Message);
        Assert.True(decided.State!.ApprovalNamed("approval-1")!.Used);
        Assert.Single(decided.State.ModelCalls); // Only draft-b; draft-a was refused on re-check.
        Assert.Equal("draft-b", decided.State.ModelCalls[0].WorkItemName);
        Assert.Contains(await store.ExecutionEventsAsync(Execution),
            e => e.Type == EventTypes.CommandRejected && e.PayloadJson.Contains("money-exhausted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefusingApprovalRecordsCommandRejectedWithApprovalRefusedAndNeverApplies()
    {
        var (pipeline, store) = await SetupAsync(
            autonomy: [new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.RequireApproval, Role: "reviewer")]);

        var started = await pipeline.SubmitAsync(Cmd("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload(App, "Publish")));
        var parked = await pipeline.SubmitAsync(Cmd("pub-refuse", started.State!.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("compose", "text", "offering-1", "Unverified output")));
        Assert.False(parked.Accepted);

        // AC-3 (refusal): refusing records CommandRejected with rule approval-refused carrying the person's reason.
        var refused = await pipeline.SubmitAsync(Cmd("decide-no", parked.State!.Revision, CommandTypes.DecideApproval, Alice,
            new DecideApprovalPayload("approval-1", Approved: false, Reason: "Missing citations")));
        Assert.True(refused.Accepted, refused.Message);
        Assert.Empty(refused.State!.Artifacts);
        var approval = refused.State.ApprovalNamed("approval-1")!;
        Assert.Equal(ApprovalStatus.Refused, approval.Status);
        Assert.Equal("alice", approval.Decider);
        Assert.Equal("Missing citations", approval.Reason);

        var rejectedEvent = (await store.ExecutionEventsAsync(Execution)).Single(e => e.Type == EventTypes.CommandRejected);
        Assert.Contains("\"rule\":\"approval-refused\"", rejectedEvent.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("Missing citations", rejectedEvent.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentCallerWithoutRoleAndSecondDeciderAreRefusedAndRepeatedKeyReturnsFirstResult()
    {
        var (pipeline, _) = await SetupAsync(
            autonomy: [new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.RequireApproval, Role: "reviewer")]);

        var started = await pipeline.SubmitAsync(Cmd("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload(App, "Check deciders")));
        var parked = await pipeline.SubmitAsync(Cmd("pub-1", started.State!.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("compose", "text", "offering-1", "Draft")));
        var rev = parked.State!.Revision;

        // AC-4: an agent can never decide (even if it has a grant).
        var byAgent = await pipeline.SubmitAsync(Cmd("by-agent", rev, CommandTypes.DecideApproval, Writer,
            new DecideApprovalPayload("approval-1", Approved: true)));
        Assert.False(byAgent.Accepted);
        Assert.Equal("approval-decide-by-agent", byAgent.Rule);
        rev = byAgent.State!.Revision;

        // AC-4: a person without the role is refused.
        var byBob = await pipeline.SubmitAsync(Cmd("by-bob", rev, CommandTypes.DecideApproval, Bob,
            new DecideApprovalPayload("approval-1", Approved: true)));
        Assert.False(byBob.Accepted);
        Assert.Equal("approval-not-decidable", byBob.Rule);
        rev = byBob.State!.Revision;

        // Alice (holds 'reviewer') approves.
        var first = await pipeline.SubmitAsync(Cmd("by-alice", rev, CommandTypes.DecideApproval, Alice,
            new DecideApprovalPayload("approval-1", Approved: true, Reason: "Approved")));
        Assert.True(first.Accepted, first.Message);
        Assert.False(first.Duplicate);

        // AC-4: repeating DecideApproval with the same idempotency key returns the first result.
        var repeated = await pipeline.SubmitAsync(Cmd("by-alice", rev, CommandTypes.DecideApproval, Alice,
            new DecideApprovalPayload("approval-1", Approved: true, Reason: "Approved")));
        Assert.True(repeated.Accepted);
        Assert.True(repeated.Duplicate);
        Assert.Single(repeated.State!.Artifacts);

        // AC-4: a second decider (Carol, who also holds 'reviewer') is refused and the first decision stands.
        var byCarol = await pipeline.SubmitAsync(Cmd("by-carol", first.State!.Revision, CommandTypes.DecideApproval, Carol,
            new DecideApprovalPayload("approval-1", Approved: false, Reason: "Too late")));
        Assert.False(byCarol.Accepted);
        Assert.Equal("approval-decided", byCarol.Rule);
        Assert.Equal(ApprovalStatus.Approved, byCarol.State!.ApprovalNamed("approval-1")!.Status);
        Assert.Equal("alice", byCarol.State.ApprovalNamed("approval-1")!.Decider);
    }

    private static async Task<(AdmissionPipeline Pipeline, InMemoryExecutionStore Store)> SetupAsync(
        IReadOnlyList<AutonomyConstraint>? autonomy = null,
        IReadOnlyList<PolicyConstraint>? policies = null,
        decimal? moneyLimit = null)
    {
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])],
            [
                new AccessPrincipal(Acme, Alice.Id, PrincipalKind.Human),
                new AccessPrincipal(Acme, Bob.Id, PrincipalKind.Human),
                new AccessPrincipal(Acme, Carol.Id, PrincipalKind.Human),
            ],
            [
                new Grant(Acme, Alice.Id, AdmissionActions.DecideApproval),
                new Grant(Acme, Bob.Id, AdmissionActions.DecideApproval),
                new Grant(Acme, Carol.Id, AdmissionActions.DecideApproval),
            ],
            [
                new RoleBinding(Acme, App, "reviewer", [Alice.Id, Carol.Id], []),
            ]), DateTimeOffset.UtcNow);

        var catalog = new AdmissionCatalog(
            [Host.Id, Writer.Id, Helper.Id],
            [
                new Grant(Acme, Host.Id, AdmissionActions.StartExecution),
                new Grant(Acme, Writer.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
                new Grant(Acme, Writer.Id, AdmissionActions.DecideApproval),
                new Grant(Acme, Helper.Id, AdmissionActions.ModelCall),
                new Grant(Acme, Helper.Id, AdmissionActions.PublishArtifact),
            ],
            autonomy: autonomy,
            policies: policies,
            money: moneyLimit is { } limit ? [new MoneyBudgetRule(limit)] : null)
            .WithAccess(registry);
        var store = new InMemoryExecutionStore();
        return (new AdmissionPipeline(store, catalog), store);
    }

    private static CommandEnvelope Cmd(string id, long? revision, string type, Principal issuer, CommandPayload payload) =>
        new(new CommandId("cmd-" + id), id, type, 1, new SubjectRef(SubjectKinds.Execution, Execution.Value),
            revision, issuer, Acme, Execution, new CorrelationId("corr-approval"), null, payload);
}
