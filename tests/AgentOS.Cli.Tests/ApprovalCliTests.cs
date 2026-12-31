using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentOS.Cli.Tests;

/// <summary>
/// CLI <c>aos approvals</c>, <c>aos approve</c> and <c>aos refuse</c> commands (ADR-0056, decision 13; AOS-W-APPROVAL-API).
/// </summary>
public class ApprovalCliTests
{
    private const string Admitted = """
        {"accepted":true,"duplicate":false,"decidingStage":"Apply","rule":"applied","rejectionCode":null,"message":"Admitted.",
         "execution":{"id":"exec-1","tenant":"acme","applicationName":"CodeHelper","phase":"Running","revision":7,"input":"x"},
         "trace":[]}
        """;

    [Fact]
    public async Task ApprovalsCommandListsActionTargetArgumentsAndDeadline()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, """
            {"executionId":"exec-1","revision":6,"approvals":[
              {"id":"approval-1","workItemName":"compose","requester":"Writer","commandType":"PublishArtifact","target":"execution:exec-1",
               "arguments":{"workItemName":"compose","content":"Release notes v1"},"stage":"Policy","rule":"require-approval",
               "role":"reviewer","status":"pending","deadline":"2026-12-25T10:30:00+00:00"}
            ]}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ApprovalsCommand.RunListAsync(["exec-1", "--tenant", "acme", "--principal", "alice"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("/v1/executions/exec-1/approvals", handler.LastUri?.PathAndQuery);
        var text = stdout.ToString();
        Assert.Contains(
            "approval-1 [compose, role=reviewer, from=Writer, pending until 2026-12-25 10:30 UTC]: PublishArtifact on execution:exec-1 (Policy: require-approval)",
            text, StringComparison.Ordinal);
        Assert.Contains("""arguments: {"workItemName":"compose","content":"Release notes v1"}""", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"order":"7","to":"রহিম","note":"a\u202eb"}""", """  arguments: {"order":"7","to":"রহিম","note":"a\u202eb"}""")]
    [InlineData(null, "  arguments: not known. The call was asked for before AgentOS kept them;")]
    public async Task ApprovalsCommandShowsAToolCallWithEverythingThatWouldBeSent(string? arguments, string line)
    {
        var body = new JsonObject
        {
            ["executionId"] = "exec-1",
            ["revision"] = 6,
            ["approvals"] = new JsonArray(new JsonObject
            {
                ["id"] = "approval-1", ["workItemName"] = "refund", ["requester"] = "Clerk", ["commandType"] = "InvokeCapability", ["target"] = "execution:exec-1",
                ["arguments"] = new JsonObject { ["workItemName"] = "refund", ["capability"] = "IssueRefund", ["effectClass"] = "write.external", ["argumentsJson"] = arguments },
                ["stage"] = "Autonomy", ["rule"] = "require-approval", ["role"] = "manager", ["status"] = "pending",
            }),
        };
        using var http = new HttpClient(new FakeApiHandler(HttpStatusCode.OK, body.ToJsonString())) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();

        Assert.Equal(0, await ApprovalsCommand.RunListAsync(["exec-1"], stdout, new StringWriter(), http));

        Assert.Contains("  tool: IssueRefund (write.external)", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains(line, stdout.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The arguments of other commands are readable in every language too, and what a reader cannot see is a code.</summary>
    [Fact]
    public async Task ApprovalsCommandShowsHiddenCharactersOfAnyCommandAsCodes()
    {
        using var http = new HttpClient(new FakeApiHandler(HttpStatusCode.OK, """
            {"executionId":"exec-1","revision":6,"approvals":[
              {"id":"approval-1","workItemName":"compose","requester":"Writer","commandType":"PublishArtifact","target":"execution:exec-1",
               "arguments":{"content":"রহিম a\u202eb\u001b[2J"},"stage":"Policy","rule":"require-approval","role":"reviewer","status":"pending"}
            ]}
            """)) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();

        Assert.Equal(0, await ApprovalsCommand.RunListAsync(["exec-1"], stdout, new StringWriter(), http));

        Assert.Contains("""arguments: {"content":"রহিম a\u202eb\u001B[2J"}""", stdout.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A run that waits for a person has not failed, and says how to go on (ADR-0064, point 4).</summary>
    [Fact]
    public async Task ALocalRunThatWaitsForAnApprovalSaysSo()
    {
        var folder = Directory.CreateTempSubdirectory("aos-waits-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "desk.aol"), """
                module demo.refunds
                capability Answer(order: Text) -> Text { effects none }
                capability IssueRefund(order: Text) -> Text { effects write.external }
                agent Clerk {
                  role "You handle refunds."
                  provides Answer
                  uses IssueRefund
                  autonomy { allow call allow publish require approval call IssueRefund by role manager }
                }
                application RefundDesk {
                  requires role manager
                  input order: Text
                  objective Main achievement { work refund = Answer(order) by Clerk }
                }
                """);
            File.WriteAllText(Path.Combine(folder, "tools.json"),
                """{ "tools": { "IssueRefund": { "effect": "write.external", "method": "POST", "baseUrl": "http://127.0.0.1:1", "path": "/refund" } } }""");
            File.WriteAllText(Path.Combine(folder, "turns.json"),
                """{ "workItems": { "refund": [ { "toolCalls": [ { "id": "c1", "name": "IssueRefund", "arguments": "{\"order\":\"7\"}" } ] } ] } }""");
            var stderr = new StringWriter();

            var exit = await Cli.RunAsync(
                ["run", "--local", Path.Combine(folder, "desk.aol"), "--offering", "o1", "--input", "7", "--turns", Path.Combine(folder, "turns.json"),
                    "--tools", Path.Combine(folder, "tools.json"), "--execution", "desk-1"], new StringWriter(), stderr, new AgentOS.Kernel.State.InMemoryExecutionStore());

            Assert.Equal(1, exit);
            Assert.Contains("aos: progress of execution desk-1 so far:", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("waiting for a person — 'refund' is waiting for approval 'approval-1' from role 'manager' to call the tool 'IssueRefund'.", stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains("this run is not stored, so it cannot go on", stderr.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("failed", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ApprovalsCommandPassesStateAndShowsDecider()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, """
            {"executionId":"exec-1","revision":8,"approvals":[
              {"id":"approval-1","workItemName":null,"requester":"Writer","commandType":"BeginModelCall","target":"execution:exec-1",
               "arguments":{},"stage":"Autonomy","rule":"require-approval","role":"reviewer","status":"refused",
               "decider":"alice","reason":"Too costly."}
            ]}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ApprovalsCommand.RunListAsync(["exec-1", "--state", "decided"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("/v1/executions/exec-1/approvals?state=decided", handler.LastUri?.PathAndQuery);
        Assert.Contains("approval-1 [role=reviewer, from=Writer, refused by alice]: BeginModelCall on execution:exec-1", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("reason: Too costly.", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApprovalsCommandPrintsMessageWhenNoneAreVisible()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, """{"executionId":"exec-1","revision":4,"approvals":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ApprovalsCommand.RunListAsync(["exec-1"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Contains("No pending approvals.", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApproveCommandSendsApprovalWithReason()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, Admitted);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ApprovalsCommand.RunApproveAsync(["exec-1", "approval-1", "Looks", "right"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("/v1/executions/exec-1/approvals/approval-1/decision", handler.LastUri?.PathAndQuery);
        var body = JsonNode.Parse(handler.LastBody!)!;
        Assert.True((bool)body["approved"]!);
        Assert.Equal("Looks right", (string?)body["reason"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)body["idempotencyKey"]));
        Assert.Contains("Approved approval-1 on exec-1 (revision 7).", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefuseCommandSendsRefusalWithoutReason()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, Admitted);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ApprovalsCommand.RunRefuseAsync(["exec-1", "approval-1"], stdout, stderr, http);

        Assert.Equal(0, exit);
        var body = JsonNode.Parse(handler.LastBody!)!;
        Assert.False((bool)body["approved"]!);
        Assert.Null(body["reason"]);
        Assert.Contains("Refused approval-1 on exec-1 (revision 7).", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecideCommandReturnsExitCode1WhenRefusedByApi()
    {
        var handler = new FakeApiHandler(HttpStatusCode.Conflict, """
            {"accepted":false,"decidingStage":"State","rule":"approval-decided","rejectionCode":"conflict",
             "message":"This approval has already been decided; the first decision stands."}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await ApprovalsCommand.RunApproveAsync(["exec-1", "approval-1"], stdout, stderr, http);

        Assert.Equal(1, exit);
        Assert.Contains("the first decision stands", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingArgumentsReturnExitCode2WithUsage()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        Assert.Equal(2, await Cli.RunAsync(["approvals"], stdout, stderr));
        Assert.Contains("aos: usage: aos approvals <execution>", stderr.ToString(), StringComparison.Ordinal);
        stderr.GetStringBuilder().Clear();

        Assert.Equal(2, await Cli.RunAsync(["approve", "exec-1"], stdout, stderr));
        Assert.Contains("aos: usage: aos approve <execution> <approval-id>", stderr.ToString(), StringComparison.Ordinal);
        stderr.GetStringBuilder().Clear();

        Assert.Equal(2, await Cli.RunAsync(["refuse"], stdout, stderr));
        Assert.Contains("aos: usage: aos refuse <execution> <approval-id>", stderr.ToString(), StringComparison.Ordinal);
    }

    private sealed class FakeApiHandler(HttpStatusCode status, string responseJson) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }
}
