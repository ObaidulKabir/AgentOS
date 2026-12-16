using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentOS.Gateways.Inference;

namespace AgentOS.Gateways.Tests;

public class ToolTurnTests
{
    private const string Key = "sk-test-0123456789abcdef";
    private static readonly ToolDefinition Search = new(
        "Search", "Searches the regulatory index.", JsonNode.Parse("""{"type":"object","properties":{"q":{"type":"string"}}}""")!);

    [Fact]
    public async Task TheModelIsSentTheToolsAndTheEarlierToolCallsAndAnswers()
    {
        var provider = new Provider(HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"Done."}}]}""");
        var gateway = Gateway(provider);

        await gateway.CompleteTurnAsync(new TurnRequest("o1",
            [
                new TurnMessage("system", "Write a brief."),
                new TurnMessage("assistant", null, [new ToolCallRequest("call-1", "Search", """{"q":"payments"}""")]),
                new TurnMessage("tool", "{\"hits\":2}", ToolCallId: "call-1"),
            ],
            [Search]));

        var sent = JsonNode.Parse(provider.Body)!.AsObject();
        Assert.Equal("model-x", sent["model"]!.GetValue<string>());
        var tool = sent["tools"]!.AsArray().Single()!;
        Assert.Equal("function", tool["type"]!.GetValue<string>());
        Assert.Equal("Search", tool["function"]!["name"]!.GetValue<string>());
        var messages = sent["messages"]!.AsArray();
        var request = messages[1]!["tool_calls"]!.AsArray().Single()!;
        Assert.Equal("call-1", request["id"]!.GetValue<string>());
        Assert.Equal("""{"q":"payments"}""", request["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("call-1", messages[2]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("{\"hits\":2}", messages[2]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task AToolRequestIsReturnedWithItsIdNameAndArguments()
    {
        var provider = new Provider(HttpStatusCode.OK, """
            {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
              {"id":"call-7","type":"function","function":{"name":"Search","arguments":"{\"q\":\"EU payments\"}"}}]}}]}
            """);

        var turn = await Gateway(provider).CompleteTurnAsync(new TurnRequest("o1", [new TurnMessage("user", "Find sources.")], [Search]));

        Assert.Null(turn.Content);
        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal("call-7", call.Id);
        Assert.Equal("Search", call.Name);
        Assert.Equal("""{"q":"EU payments"}""", call.ArgumentsJson);
    }

    [Fact]
    public async Task APlainAnswerHasTextAndNoToolRequests()
    {
        var provider = new Provider(HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"A brief."}}]}""");

        var turn = await Gateway(provider).CompleteTurnAsync(new TurnRequest("o1", [new TurnMessage("user", "Write.")], []));

        Assert.Equal("A brief.", turn.Content);
        Assert.Empty(turn.ToolCalls);
        Assert.DoesNotContain("\"tools\"", provider.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCostComesFromTheTokenCountsWhenAPriceIsKnown()
    {
        var provider = new Provider(HttpStatusCode.OK,
            """{"choices":[{"message":{"role":"assistant","content":"A brief."}}],"usage":{"prompt_tokens":1000000,"completion_tokens":500000}}""");
        var connection = new ProviderConnection(new Uri("https://example.test/v1"), "model-x", Key, new TokenPrice(1m, 4m));

        var turn = await new OpenAiCompatibleInferenceGateway(new Dictionary<string, ProviderConnection> { ["o1"] = connection }, new HttpClient(provider))
            .CompleteTurnAsync(new TurnRequest("o1", [new TurnMessage("user", "Write.")], []));

        Assert.Equal(3m, turn.CostUsd);
    }

    [Fact]
    public async Task AToolRequestWithoutANameIsRefused()
    {
        var provider = new Provider(HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","tool_calls":[{"id":"c","function":{}}]}}]}""");

        var problem = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteTurnAsync(new TurnRequest("o1", [new TurnMessage("user", "x")], [Search])));

        Assert.Contains("without an id or a name", problem.Message);
    }

    [Fact]
    public async Task AnAnswerWithNeitherTextNorAToolRequestIsRefused()
    {
        var provider = new Provider(HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":""}}]}""");

        var problem = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteTurnAsync(new TurnRequest("o1", [new TurnMessage("user", "x")], [])));

        Assert.Contains("neither text nor a tool request", problem.Message);
    }

    [Fact]
    public async Task AProviderErrorIsAFailedCallWithTheProvidersMessage()
    {
        var provider = new Provider(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limited"}}""");

        var problem = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteTurnAsync(new TurnRequest("o1", [new TurnMessage("user", "x")], [])));

        Assert.Contains("429", problem.Message);
        Assert.Contains("rate limited", problem.Message);
    }

    private static OpenAiCompatibleInferenceGateway Gateway(Provider provider)
    {
        var connection = new ProviderConnection(new Uri("https://example.test/v1"), "model-x", Key);
        return new OpenAiCompatibleInferenceGateway(new Dictionary<string, ProviderConnection> { ["o1"] = connection }, new HttpClient(provider));
    }

    /// <summary>Answers with one status and body, and keeps the last request body it was sent.</summary>
    private sealed class Provider(HttpStatusCode status, string answer) : HttpMessageHandler
    {
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
