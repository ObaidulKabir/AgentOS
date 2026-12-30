using System.Net;
using System.Text;

namespace AgentOS.Cli.Tests;

/// <summary>
/// CLI <c>aos follow &lt;execution&gt; [--output]</c> command (ADR-0057, decision 7; DevWeave AOS-W-STREAM-EVENT-API).
/// </summary>
public class FollowCliTests
{
    [Fact]
    public async Task FollowWithOutputSwitchRequestsOutputTrueAndPrintsPartsResetAndEvents()
    {
        const string sse =
            "event: output\n" +
            "data: {\"workItemName\":\"summarize\",\"callKey\":\"k1\",\"attempt\":1,\"offset\":0,\"text\":\"Partial\"}\n\n" +
            "event: output-reset\n" +
            "data: {\"workItemName\":\"summarize\",\"callKey\":\"k1\",\"attempt\":1}\n\n" +
            "event: output\n" +
            "data: {\"workItemName\":\"summarize\",\"callKey\":\"k1\",\"attempt\":2,\"offset\":0,\"text\":\"Hello, \"}\n\n" +
            "event: output\n" +
            "data: {\"workItemName\":\"summarize\",\"callKey\":\"k1\",\"attempt\":2,\"offset\":7,\"text\":\"world!\"}\n\n" +
            "id: 1\n" +
            "event: Execution.Completed\n" +
            "data: {\"id\":\"ev-1\",\"type\":\"Execution.Completed\",\"sequence\":1,\"occurredAt\":\"2026-12-24T00:00:00Z\",\"actor\":\"host\",\"origin\":\"System\",\"correlationId\":\"c1\",\"causationId\":null,\"payload\":{}}\n\n";

        var handler = new FakeSseHandler(sse);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await FollowCommand.RunAsync(["exec-1", "--output", "--tenant", "acme", "--principal", "alice"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("/v1/executions/exec-1/events/stream?output=true", handler.LastUri?.PathAndQuery);
        var text = stdout.ToString();
        Assert.Contains("Partial", text, StringComparison.Ordinal);
        Assert.Contains("[output reset: summarize attempt 1]", text, StringComparison.Ordinal);
        Assert.Contains("Hello, world!", text, StringComparison.Ordinal);
        Assert.Contains("#1 Execution.Completed", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FollowWithoutOutputSwitchDoesNotRequestOutputTrue()
    {
        const string sse =
            "id: 1\n" +
            "event: Execution.Completed\n" +
            "data: {\"id\":\"ev-1\",\"type\":\"Execution.Completed\",\"sequence\":1,\"occurredAt\":\"2026-12-24T00:00:00Z\",\"actor\":\"host\",\"origin\":\"System\",\"correlationId\":\"c1\",\"causationId\":null,\"payload\":{}}\n\n";

        var handler = new FakeSseHandler(sse);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await FollowCommand.RunAsync(["exec-1"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("/v1/executions/exec-1/events/stream", handler.LastUri?.PathAndQuery);
        Assert.Contains("#1 Execution.Completed", stdout.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"acceptance\":\"Rejected\"}", "acceptance Rejected")]
    [InlineData("{}", null)]
    [InlineData("null", null)]
    public async Task FollowSaysHowTheOutcomeStandsWhenTheLastEventNamesIt(string payload, string? expected)
    {
        var sse = "id: 1\nevent: Execution.Failed\ndata: {\"id\":\"ev-1\",\"type\":\"Execution.Failed\",\"sequence\":1,\"occurredAt\":\"2026-12-24T00:00:00Z\",\"actor\":\"host\","
            + "\"origin\":\"System\",\"correlationId\":\"c1\",\"causationId\":null,\"payload\":" + payload + "}\n\n";
        using var http = new HttpClient(new FakeSseHandler(sse)) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();

        await FollowCommand.RunAsync(["exec-1"], stdout, new StringWriter(), http);

        var lines = stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected is null ? ["#1 Execution.Failed"] : ["#1 Execution.Failed", expected], lines);
    }

    [Fact]
    public async Task MissingExecutionReturnsExitCode2()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        Assert.Equal(2, await FollowCommand.RunAsync([], stdout, stderr));
    }

    private sealed class FakeSseHandler(string sseBody) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream"),
            };
            return Task.FromResult(response);
        }
    }
}
