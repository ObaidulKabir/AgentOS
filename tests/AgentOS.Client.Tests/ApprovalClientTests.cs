using System.Net;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Client.Tests;

/// <summary>
/// SDK <see cref="AgentOsClient.ListApprovalsAsync"/> and <see cref="AgentOsClient.DecideApprovalAsync"/> against a live API
/// host (ADR-0056, decisions 13 and 14; AOS-W-APPROVAL-API).
/// </summary>
public class ApprovalClientTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal HostPrincipal = new(new PrincipalId("aos-host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private const string App = "CodeHelper";

    [Fact]
    public async Task ClientListsAndDecidesApprovalAndEnforcesRoleVisibility()
    {
        await using var host = await Host.StartAsync();
        await host.ParkPublishAsync("exec-sdk-a1", "Release notes v1");
        var alice = host.ClientFor("alice");
        var bob = host.ClientFor("bob");

        var list = await alice.ListApprovalsAsync("exec-sdk-a1");
        var approval = Assert.Single(list.Approvals);
        Assert.Equal("approval-1", approval.Id);
        Assert.Equal("compose", approval.WorkItemName);
        Assert.Equal("PublishArtifact", approval.CommandType);
        Assert.Equal("execution:exec-sdk-a1", approval.Target);
        Assert.Equal("Release notes v1", approval.Arguments.GetProperty("content").GetString());
        Assert.Null(approval.ToolCall);
        Assert.Equal("reviewer", approval.Role);
        Assert.True(approval.IsPending);
        Assert.NotNull(approval.Deadline);

        // Bob holds no 'reviewer' role: he sees nothing and cannot decide.
        Assert.Empty((await bob.ListApprovalsAsync("exec-sdk-a1")).Approvals);
        var bobError = await Assert.ThrowsAsync<NotFoundException>(() => bob.DecideApprovalAsync("exec-sdk-a1", "approval-1", approved: true));
        Assert.Equal(HttpStatusCode.NotFound, bobError.Status);

        // Alice approves; the parked command takes effect.
        var decided = await alice.DecideApprovalAsync("exec-sdk-a1", "approval-1", approved: true, reason: "Fine.", idempotencyKey: "sdk-dec-1");
        Assert.False(decided.Duplicate);
        Assert.Equal("applied", decided.Rule);
        Assert.Single((await host.Store.FindExecutionAsync(new ExecutionId("exec-sdk-a1")))!.Artifacts);

        // The same key again is the same decision, not a second one.
        var again = await alice.DecideApprovalAsync("exec-sdk-a1", "approval-1", approved: true, reason: "Fine.", idempotencyKey: "sdk-dec-1");
        Assert.True(again.Duplicate);

        // A second decision with a new key is refused, and the first stands.
        var second = await Assert.ThrowsAsync<CommandRejectedException>(() =>
            alice.DecideApprovalAsync("exec-sdk-a1", "approval-1", approved: false, idempotencyKey: "sdk-dec-2"));
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        var decidedList = await alice.ListApprovalsAsync("exec-sdk-a1", state: "decided");
        var done = Assert.Single(decidedList.Approvals);
        Assert.Equal("approved", done.Status);
        Assert.Equal("alice", done.Decider);
        Assert.Equal("Fine.", done.Reason);
    }

    [Theory]
    [InlineData("""{"order":"7","amount":120.50}""")]
    [InlineData(null)]
    public async Task AToolCallIsReadFromAnApprovalWithTheArgumentsThatWouldBeSent(string? arguments)
    {
        await using var host = await Host.StartAsync();
        await host.ParkToolCallAsync("exec-sdk-tool", arguments);

        var approval = Assert.Single((await host.ClientFor("alice").ListApprovalsAsync("exec-sdk-tool")).Approvals);

        Assert.Equal(new RequestedToolCall("IssueRefund", "write.external", arguments), approval.ToolCall);
        Assert.Empty((await host.ClientFor("bob").ListApprovalsAsync("exec-sdk-tool")).Approvals);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _url;
        private readonly List<HttpClient> _clients = [];

        private Host(WebApplication app, AdmissionPipeline pipeline, InMemoryExecutionStore store)
        {
            _app = app;
            _url = new Uri(app.Urls.Single());
            Pipeline = pipeline;
            Store = store;
        }

        public AdmissionPipeline Pipeline { get; }

        public InMemoryExecutionStore Store { get; }

        public static async Task<Host> StartAsync()
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            PrincipalId alice = new("alice"), bob = new("bob");
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"])],
                [new AccessPrincipal(Acme, alice, PrincipalKind.Human), new AccessPrincipal(Acme, bob, PrincipalKind.Human)],
                [
                    new Grant(Acme, alice, AdmissionActions.ReadExecution),
                    new Grant(Acme, alice, AdmissionActions.DecideApproval),
                    new Grant(Acme, bob, AdmissionActions.ReadExecution),
                    new Grant(Acme, bob, AdmissionActions.DecideApproval),
                ],
                [new RoleBinding(Acme, App, "reviewer", [alice], [])]), DateTimeOffset.UtcNow);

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
            return new Host(app, pipeline, store);
        }

        public async Task ParkPublishAsync(string executionId, string content)
        {
            var started = await Pipeline.SubmitAsync(Cmd($"start-{executionId}", null, CommandTypes.StartExecution, HostPrincipal, executionId,
                new StartExecutionPayload(App, "Ship change")));
            Assert.True(started.Accepted, started.Message);
            var parked = await Pipeline.SubmitAsync(Cmd($"publish-{executionId}-compose", started.State!.Revision, CommandTypes.PublishArtifact, Writer, executionId,
                new PublishArtifactPayload("compose", "text", "offering-1", content)));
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

        public AgentOsClient ClientFor(string principal)
        {
            var http = new HttpClient { BaseAddress = _url };
            http.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Acme.Value);
            http.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, principal);
            _clients.Add(http);
            return new AgentOsClient(http, tokens: null);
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
