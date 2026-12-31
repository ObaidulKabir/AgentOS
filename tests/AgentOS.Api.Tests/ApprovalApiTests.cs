using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Api.Tests;

/// <summary>
/// Listing and deciding approvals through the REST API and the Explain API (ADR-0056, decisions 13 to 15; AOS-W-APPROVAL-API).
/// The parked command is submitted straight to admission, as the runner would, so these tests need no model.
/// </summary>
public class ApprovalApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");
    private static readonly Principal HostPrincipal = new(new PrincipalId("aos-host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private const string App = "CodeHelper";

    [Fact]
    public async Task RoleHolderSeesActionTargetAndArgumentsApprovesAndExplainRecordsDecisionAndReadmission()
    {
        await using var host = await ApprovalHost.StartAsync();
        const string id = "exec-appr-1";
        await host.ParkPublishAsync(id, "Release notes v1");

        // AC-10: a role holder sees the request with its action, target and arguments.
        var listed = await host.ClientFor(Acme, "alice").GetFromJsonAsync<ApprovalListResponse>($"/v1/executions/{id}/approvals", Json);
        var approval = Assert.Single(listed!.Approvals);
        Assert.Equal("approval-1", approval.Id);
        Assert.Equal("compose", approval.WorkItemName);
        Assert.Equal("Writer", approval.Requester);
        Assert.Equal(CommandTypes.PublishArtifact, approval.CommandType);
        Assert.Equal($"execution:{id}", approval.Target);
        Assert.Equal("Release notes v1", approval.Arguments.GetProperty("content").GetString());
        Assert.Equal("Policy", approval.Stage);
        Assert.Equal("require-approval", approval.Rule);
        Assert.Equal("reviewer", approval.Role);
        Assert.Equal("pending", approval.Status);
        Assert.NotNull(approval.Deadline);
        Assert.Null(approval.Decider);

        // AC-10: a caller without the role, and another tenant, learn nothing.
        var bobList = await host.ClientFor(Acme, "bob").GetFromJsonAsync<ApprovalListResponse>($"/v1/executions/{id}/approvals", Json);
        Assert.Empty(bobList!.Approvals);
        Assert.Equal(HttpStatusCode.NotFound, (await host.ClientFor(Other, "outsider").GetAsync($"/v1/executions/{id}/approvals")).StatusCode);

        // AC-2 through the API: alice approves; the parked command is checked again and takes effect.
        var decided = await host.ClientFor(Acme, "alice").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new { approved = true, reason = "Checked the notes.", idempotencyKey = "alice-1" }, Json);
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var body = await decided.Content.ReadFromJsonAsync<AdmissionResponse>(Json);
        Assert.True(body!.Accepted);
        var state = await host.Store.FindExecutionAsync(new ExecutionId(id));
        Assert.Equal("Release notes v1", Assert.Single(state!.Artifacts).Content);

        // The default list shows pending requests only; 'decided' shows who decided and why.
        Assert.Empty((await host.ClientFor(Acme, "alice").GetFromJsonAsync<ApprovalListResponse>($"/v1/executions/{id}/approvals", Json))!.Approvals);
        var done = Assert.Single((await host.ClientFor(Acme, "alice").GetFromJsonAsync<ApprovalListResponse>($"/v1/executions/{id}/approvals?state=decided", Json))!.Approvals);
        Assert.Equal("approved", done.Status);
        Assert.Equal("alice", done.Decider);
        Assert.Equal("Checked the notes.", done.Reason);

        // AC-10: the event stream shows the request and the decision.
        var events = await host.ClientFor(Acme, "alice").GetFromJsonAsync<EventListResponse>($"/v1/executions/{id}/events", Json);
        Assert.Contains(events!.Events, e => e.Type == EventTypes.ApprovalRequested);
        Assert.Contains(events.Events, e => e.Type == EventTypes.ApprovalDecided);

        // Decision 15: the Explain API lists the request, who decided it and when, the reason, and that the re-check passed.
        var explained = await host.ClientFor(Acme, "alice").GetFromJsonAsync<StepExplanation>($"/v1/executions/{id}/explanation?workItem=compose", Json);
        var summary = Assert.Single(explained!.Approvals!);
        Assert.Equal("approval-1", summary.Id);
        Assert.Equal(CommandTypes.PublishArtifact, summary.CommandType);
        Assert.Equal("reviewer", summary.Role);
        Assert.Equal("approved", summary.Status);
        Assert.Equal("alice", summary.Decider);
        Assert.NotNull(summary.DecidedAt);
        Assert.Contains(events.Events, e => e.Type == EventTypes.ApprovalDecided && e.Sequence == summary.DecidedAt);
        Assert.Equal("Checked the notes.", summary.Reason);
        Assert.True(summary.Readmitted);
        Assert.Contains(explained.Commands, c => c.Command == CommandTypes.PublishArtifact && !c.Admitted && c.DecidingStage == nameof(AdmissionStage.ApprovalRouting));
        Assert.Contains(explained.Commands, c => c.Command == CommandTypes.PublishArtifact && c.Admitted);
    }

    [Fact]
    public async Task CallerWithoutRoleGetsSameAnswerAsMissingApprovalAndFirstDecisionStands()
    {
        await using var host = await ApprovalHost.StartAsync();
        const string id = "exec-appr-2";
        await host.ParkPublishAsync(id, "Secret change");

        // AC-4: bob holds no 'reviewer' role. Deciding gets the same status and body as an approval that does not exist.
        var bobExisting = await host.ClientFor(Acme, "bob").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new { approved = true, idempotencyKey = "bob-1" }, Json);
        var bobMissing = await host.ClientFor(Acme, "bob").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-999/decision", new { approved = true, idempotencyKey = "bob-2" }, Json);
        Assert.Equal(HttpStatusCode.NotFound, bobExisting.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, bobMissing.StatusCode);
        Assert.Equal(await bobMissing.Content.ReadAsStringAsync(), await bobExisting.Content.ReadAsStringAsync());

        // An API caller is a person or a service, never an agent: the agent's name here has no grant to decide.
        var asAgentName = await host.ClientFor(Acme, "Writer").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new { approved = true, idempotencyKey = "writer-1" }, Json);
        Assert.Equal(HttpStatusCode.Forbidden, asAgentName.StatusCode);

        // Another tenant gets 404 too.
        var outsider = await host.ClientFor(Other, "outsider").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new { approved = true }, Json);
        Assert.Equal(HttpStatusCode.NotFound, outsider.StatusCode);

        // AC-4: alice refuses first; carol, who also holds the role, is refused and the first decision stands.
        var refused = await host.ClientFor(Acme, "alice").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new { approved = false, reason = "Not this week.", idempotencyKey = "alice-1" }, Json);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var second = await host.ClientFor(Acme, "carol").PostAsJsonAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new { approved = true, idempotencyKey = "carol-1" }, Json);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var secondBody = await second.Content.ReadFromJsonAsync<AdmissionResponse>(Json);
        Assert.Equal("approval-decided", secondBody!.Rule);

        var all = Assert.Single((await host.ClientFor(Acme, "carol").GetFromJsonAsync<ApprovalListResponse>($"/v1/executions/{id}/approvals?state=all", Json))!.Approvals);
        Assert.Equal("refused", all.Status);
        Assert.Equal("alice", all.Decider);
        Assert.Empty((await host.Store.FindExecutionAsync(new ExecutionId(id)))!.Artifacts);

        var explained = await host.ClientFor(Acme, "alice").GetFromJsonAsync<StepExplanation>($"/v1/executions/{id}/explanation?workItem=compose", Json);
        var summary = Assert.Single(explained!.Approvals!);
        Assert.Equal("refused", summary.Status);
        Assert.Null(summary.Readmitted);
    }

    /// <summary>ADR-0064, point 6: a role holder sees everything that is sent. Everyone who may read the execution sees only that it was withheld.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheArgumentsOfAToolCallAreShownToARoleHolderAndWithheldEverywhereElse(bool approved)
    {
        await using var host = await ApprovalHost.StartAsync();
        const string id = "exec-appr-tool";
        const string marker = "ZEBRA-4711";
        const string arguments = $$"""{"order":"{{marker}}","amount":120.50}""";
        await host.ParkToolCallAsync(id, arguments);

        var list = await host.ClientFor(Acme, "alice").GetFromJsonAsync<ApprovalListResponse>($"/v1/executions/{id}/approvals", Json);
        var shown = Assert.Single(list!.Approvals).Arguments;
        Assert.Equal(("IssueRefund", "write.external", arguments),
            (shown.GetProperty("capability").GetString(), shown.GetProperty("effectClass").GetString(), shown.GetProperty("argumentsJson").GetString()));
        var refusedLook = await host.ClientFor(Acme, "bob").GetStringAsync($"/v1/executions/{id}/approvals?state=all");
        Assert.Contains("\"approvals\":[]", refusedLook, StringComparison.Ordinal);

        var decided = await host.ClientFor(Acme, "alice").PostAsJsonAsync($"/v1/executions/{id}/approvals/approval-1/decision", new { approved }, Json);
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var hash = Assert.Single((await host.Store.FindExecutionAsync(new ExecutionId(id)))!.Approvals!).CommandHash;
        var alice = host.ClientFor(Acme, "alice");
        var explained = await alice.GetFromJsonAsync<StepExplanation>($"/v1/executions/{id}/explanation?workItem=compose", Json);
        var approval = Assert.Single(explained!.Approvals!);
        Assert.Equal(("IssueRefund", true, approved ? "approved" : "refused"), (approval.Tool, approval.ArgumentsWithheld, approval.Status));
        Assert.Contains(explained.Commands, c => c.Command == CommandTypes.InvokeCapability && !c.Admitted && c.DecidingStage == nameof(AdmissionStage.ApprovalRouting));
        if (approved)
        {
            Assert.Equal(new ToolCallSummary("IssueRefund", "write.external", null, "approval-1", ArgumentsWithheld: true), Assert.Single(explained.ToolCalls));
        }

        foreach (var text in new[]
        {
            refusedLook,
            await decided.Content.ReadAsStringAsync(),
            await alice.GetStringAsync($"/v1/executions/{id}"),
            await alice.GetStringAsync($"/v1/executions/{id}/events"),
            await alice.GetStringAsync($"/v1/executions/{id}/explanation?workItem=compose"),
        })
        {
            Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
            Assert.DoesNotContain(hash, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task BadRequestsAndCallersWithoutGrantsAreRefused()
    {
        await using var host = await ApprovalHost.StartAsync();
        const string id = "exec-appr-3";
        await host.ParkPublishAsync(id, "Draft");

        Assert.Equal(HttpStatusCode.BadRequest, (await host.ClientFor(Acme, "alice").GetAsync($"/v1/executions/{id}/approvals?state=bogus")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.ClientFor(Acme, "dave").GetAsync($"/v1/executions/{id}/approvals")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.ClientFor(Acme, "alice").GetAsync("/v1/executions/exec-missing/approvals")).StatusCode);

        var noDecision = await host.ClientFor(Acme, "alice").PostAsJsonAsync($"/v1/executions/{id}/approvals/approval-1/decision", new { reason = "?" }, Json);
        Assert.Equal(HttpStatusCode.BadRequest, noDecision.StatusCode);
        var notJson = await host.ClientFor(Acme, "alice").PostAsync(
            $"/v1/executions/{id}/approvals/approval-1/decision", new StringContent("{", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, notJson.StatusCode);

        // Nothing was decided by the bad requests.
        Assert.Equal(ApprovalStatus.Pending, Assert.Single((await host.Store.FindExecutionAsync(new ExecutionId(id)))!.Approvals!).Status);
    }

    internal sealed class ApprovalHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _url;
        private readonly List<HttpClient> _clients = [];

        private ApprovalHost(WebApplication app, AdmissionPipeline pipeline, InMemoryExecutionStore store)
        {
            _app = app;
            _url = new Uri(app.Urls.Single());
            Pipeline = pipeline;
            Store = store;
        }

        public AdmissionPipeline Pipeline { get; }

        public InMemoryExecutionStore Store { get; }

        public static async Task<ApprovalHost> StartAsync()
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            PrincipalId alice = new("alice"), bob = new("bob"), carol = new("carol"), dave = new("dave"), outsider = new("outsider");
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"]), new AccessTenant(Other, ["local"])],
                [
                    new AccessPrincipal(Acme, alice, PrincipalKind.Human),
                    new AccessPrincipal(Acme, bob, PrincipalKind.Human),
                    new AccessPrincipal(Acme, carol, PrincipalKind.Human),
                    new AccessPrincipal(Acme, dave, PrincipalKind.Human),
                    new AccessPrincipal(Other, outsider, PrincipalKind.Human),
                ],
                [
                    new Grant(Acme, alice, AdmissionActions.ReadExecution),
                    new Grant(Acme, alice, AdmissionActions.DecideApproval),
                    new Grant(Acme, bob, AdmissionActions.ReadExecution),
                    new Grant(Acme, bob, AdmissionActions.DecideApproval),
                    new Grant(Acme, carol, AdmissionActions.DecideApproval),
                    new Grant(Other, outsider, AdmissionActions.ReadExecution),
                    new Grant(Other, outsider, AdmissionActions.DecideApproval),
                ],
                [new RoleBinding(Acme, App, "reviewer", [alice, carol], [])]), DateTimeOffset.UtcNow);

            var catalog = new AdmissionCatalog(
                [HostPrincipal.Id, Writer.Id],
                [
                    new Grant(Acme, HostPrincipal.Id, AdmissionActions.StartExecution),
                    new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
                    new Grant(Acme, Writer.Id, AdmissionActions.CapabilityInvoke),
                ],
                autonomy:
                [
                    new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
                    new AutonomyConstraint(Writer.Id, AdmissionActions.CapabilityInvoke, AutonomyVerdict.Allow),
                ],
                policies:
                [
                    new PolicyConstraint(AdmissionActions.PublishArtifact, AutonomyVerdict.RequireApproval, Role: "reviewer"),
                    new PolicyConstraint(AdmissionActions.InvokeTool("IssueRefund"), AutonomyVerdict.RequireApproval, Role: "reviewer"),
                ])
                .WithAccess(registry);
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, catalog);
            var app = ExecutionApi.Create(store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0", holdsRole: registry.HoldsRole);
            await app.StartAsync();
            return new ApprovalHost(app, pipeline, store);
        }

        /// <summary>Starts an execution and has the agent publish for step <c>compose</c>, which the policy parks for a reviewer.</summary>
        public async Task ParkPublishAsync(string executionId, string content)
        {
            var started = await Pipeline.SubmitAsync(Cmd($"start-{executionId}", null, CommandTypes.StartExecution, HostPrincipal, executionId,
                new StartExecutionPayload(App, "Ship change")));
            Assert.True(started.Accepted, started.Message);

            // The id ends with the execution and the work item, as the runner's command ids do.
            var parked = await Pipeline.SubmitAsync(Cmd($"publish-{executionId}-compose", started.State!.Revision, CommandTypes.PublishArtifact, Writer, executionId,
                new PublishArtifactPayload("compose", "text", "offering-1", content)));
            Assert.False(parked.Accepted);
            Assert.Equal("approval-required", parked.RejectionCode);
        }

        /// <summary>Starts an execution and has the agent ask for the tool <c>IssueRefund</c>, which the policy parks for a reviewer.</summary>
        public async Task ParkToolCallAsync(string executionId, string? argumentsJson)
        {
            var started = await Pipeline.SubmitAsync(Cmd($"start-{executionId}", null, CommandTypes.StartExecution, HostPrincipal, executionId,
                new StartExecutionPayload(App, "Refund")));
            Assert.True(started.Accepted, started.Message);
            var parked = await Pipeline.SubmitAsync(Cmd($"invoke:{executionId}:compose:tool:1:c1", started.State!.Revision, CommandTypes.InvokeCapability, Writer, executionId,
                new InvokeCapabilityPayload("compose", "IssueRefund", "write.external", "tool:1:c1", argumentsJson)));
            Assert.Equal("approval-required", parked.RejectionCode);
        }

        public HttpClient ClientFor(TenantId tenant, string principal)
        {
            var client = new HttpClient { BaseAddress = _url };
            client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, tenant.Value);
            client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, principal);
            _clients.Add(client);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }

            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        private static CommandEnvelope Cmd(string id, long? revision, string type, Principal issuer, string executionId, CommandPayload payload) =>
            new(new CommandId(id), id, type, 1, new SubjectRef(SubjectKinds.Execution, executionId),
                revision, issuer, Acme, new ExecutionId(executionId), new CorrelationId("corr-" + executionId), null, payload);
    }
}
