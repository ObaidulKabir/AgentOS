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
