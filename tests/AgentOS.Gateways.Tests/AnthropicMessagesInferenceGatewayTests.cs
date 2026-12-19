using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentOS.Gateways.Inference;

namespace AgentOS.Gateways.Tests;

public class AnthropicMessagesInferenceGatewayTests
{
    private const string Key = "sk-ant-test-0123456789abcdef";
    private const string PlainAnswer = """{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"text","text":"A short brief."}],"stop_reason":"end_turn"}""";
    private static readonly ToolDefinition Search = new(
        "Search", "Searches the regulatory index.", JsonNode.Parse("""{"type":"object","properties":{"q":{"type":"string"}}}""")!);

    [Theory]
    [InlineData("https://api.anthropic.com/v1")]
    [InlineData("https://api.anthropic.com/v1/")]
    public async Task SendsTheInstructionAndInputToMessagesWithTheKey(string baseUrl)
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, PlainAnswer);
        var gateway = Gateway(provider, baseUrl);

        var response = await gateway.CompleteAsync(Request());

        Assert.Equal(new InferenceResponse("claude", "A short brief."), response);
        var sent = Assert.Single(provider.Sent);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://api.anthropic.com/v1/messages", sent.Uri.AbsoluteUri);
        Assert.Equal(Key, sent.ApiKey);
        Assert.Equal("2023-06-01", sent.AnthropicVersion);
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Equal("claude-sonnet-4-5", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("You write briefs.", body.RootElement.GetProperty("system").GetString());
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("EU payments", messages[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(""","usage":{"input_tokens":1000,"output_tokens":500}""", "0.0006")]
    [InlineData(""","usage":{"input_tokens":1000}""", null)]
    [InlineData("", null)]
    public async Task ReportsTheCostFromTheProvidersTokenCountsAndTheConfiguredPrice(string usage, string? cost)
    {
        var body = """{"content":[{"type":"text","text":"A short brief."}]""" + usage + "}";
        var connection = new ProviderConnection(
            new Uri("https://api.anthropic.com/v1"), "m", Key, new TokenPrice(0.15m, 0.90m), InferenceAdapterKind.AnthropicMessages);
        var gateway = new AnthropicMessagesInferenceGateway(
            new Dictionary<string, ProviderConnection> { ["claude"] = connection },
            new HttpClient(FakeProvider.Answering(HttpStatusCode.OK, body)));

        var response = await gateway.CompleteAsync(Request());

        Assert.Equal(cost is null ? null : decimal.Parse(cost, System.Globalization.CultureInfo.InvariantCulture), response.CostUsd);
    }

    [Theory]
    [InlineData(null, 8192)]
    [InlineData(16000, 16000)]
    public async Task SendsTheConfiguredOutputLimitOrItsOwn(int? configured, int expected)
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, PlainAnswer);

        await LimitedGateway(provider, configured).CompleteAsync(Request());

        using var body = JsonDocument.Parse(Assert.Single(provider.Sent).Body);
        Assert.Equal(expected, body.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task AnAnswerCutOffAtItsLimitIsAFailedCall()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, """{"content":[{"type":"text","text":"Half a bri"}],"stop_reason":"max_tokens"}""");

        var failure = await Assert.ThrowsAsync<InferenceException>(() => LimitedGateway(provider, 10).CompleteAsync(Request()));

        Assert.StartsWith("Offering 'claude' was cut off at its output limit of 10 tokens", failure.Message);
        Assert.False(failure.IsTransportFailure);
    }

    private static AnthropicMessagesInferenceGateway LimitedGateway(FakeProvider provider, int? limit) =>
        new(new Dictionary<string, ProviderConnection>
        {
            ["claude"] = new(new Uri("https://api.anthropic.com/v1"), "m", Key, null, InferenceAdapterKind.AnthropicMessages, limit),
        }, new HttpClient(provider));

    [Fact]
    public async Task AToolRequestIsReturnedWithItsIdNameAndArguments()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, """
            {"content":[{"type":"tool_use","id":"call-7","name":"Search","input":{"q":"EU payments"}}],"stop_reason":"tool_use"}
            """);

        var turn = await Gateway(provider).CompleteTurnAsync(new TurnRequest("claude", [new TurnMessage("user", "Find sources.")], [Search]));

        Assert.Null(turn.Content);
        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal("call-7", call.Id);
        Assert.Equal("Search", call.Name);
        Assert.Equal("""{"q":"EU payments"}""", call.ArgumentsJson);
    }

    [Fact]
    public async Task TheModelIsSentTheToolsAndEarlierToolCallsAndAnswers()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, """{"content":[{"type":"text","text":"Done."}],"stop_reason":"end_turn"}""");
        var gateway = Gateway(provider);

        await gateway.CompleteTurnAsync(new TurnRequest("claude",
            [
                new TurnMessage("system", "Write a brief."),
                new TurnMessage("assistant", null, [new ToolCallRequest("call-1", "Search", """{"q":"payments"}""")]),
                new TurnMessage("tool", "{\"hits\":2}", ToolCallId: "call-1"),
            ],
            [Search]));

        var sent = JsonNode.Parse(provider.Sent.Single().Body)!.AsObject();
        Assert.Equal("claude-sonnet-4-5", sent["model"]!.GetValue<string>());
        Assert.Equal("Write a brief.", sent["system"]!.GetValue<string>());
        var tool = sent["tools"]!.AsArray().Single()!;
        Assert.Equal("Search", tool["name"]!.GetValue<string>());
        Assert.Equal("object", tool["input_schema"]!["type"]!.GetValue<string>());
        var messages = sent["messages"]!.AsArray();
        Assert.Equal("assistant", messages[0]!["role"]!.GetValue<string>());
        var toolUse = messages[0]!["content"]!.AsArray().Single()!;
        Assert.Equal("tool_use", toolUse["type"]!.GetValue<string>());
        Assert.Equal("call-1", toolUse["id"]!.GetValue<string>());
        Assert.Equal("payments", toolUse["input"]!["q"]!.GetValue<string>());
        Assert.Equal("user", messages[1]!["role"]!.GetValue<string>());
        var toolResult = messages[1]!["content"]!.AsArray().Single()!;
        Assert.Equal("tool_result", toolResult["type"]!.GetValue<string>());
        Assert.Equal("call-1", toolResult["tool_use_id"]!.GetValue<string>());
        Assert.Equal("{\"hits\":2}", toolResult["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task AProviderErrorSaysWhatTheProviderSaidButNeverTheKey()
    {
        var provider = FakeProvider.Answering(
            HttpStatusCode.Unauthorized, $$$"""{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key {{{Key}}}"}}""");

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.Equal("Offering 'claude' failed: the provider answered 401: invalid x-api-key [redacted].", failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task AFiveHundredIsATransportFailure()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.InternalServerError, """{"type":"error","error":{"message":"overloaded"}}""");

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.True(failure.IsTransportFailure);
        Assert.Contains("500", failure.Message);
    }

    [Fact]
    public async Task AnUnreachableProviderIsATransportFailure()
    {
        var provider = new FakeProvider((_, _) => throw new HttpRequestException("No such host is known."));

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.True(failure.IsTransportFailure);
        Assert.Equal("Offering 'claude' could not be reached: No such host is known.", failure.Message);
    }

    [Fact]
    public async Task RoutedGatewaySendsAnthropicAndOpenAiOfferingsToTheMatchingAdapter()
    {
        var provider = new FakeProvider((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var answer = path.EndsWith("/messages", StringComparison.Ordinal)
                ? """{"content":[{"type":"text","text":"from anthropic"}]}"""
                : """{"choices":[{"message":{"role":"assistant","content":"from openai"}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json"),
            });
        });
        var connections = new Dictionary<string, ProviderConnection>
        {
            ["claude"] = new(new Uri("https://api.anthropic.com/v1"), "claude-sonnet-4-5", Key, adapter: InferenceAdapterKind.AnthropicMessages),
            ["brief"] = new(new Uri("https://openrouter.ai/api/v1"), "openai/gpt-4o-mini", "sk-or-test"),
        };
        var gateway = RoutedInferenceGateway.ForConnections(connections, new HttpClient(provider));

        var anthropic = await gateway.CompleteAsync(new InferenceRequest("claude", "w", "sys", "in", "k1"));
        var openAi = await gateway.CompleteAsync(new InferenceRequest("brief", "w", "sys", "in", "k2"));

        Assert.Equal("from anthropic", anthropic.Content);
        Assert.Equal("from openai", openAi.Content);
        Assert.Equal(2, provider.Sent.Count);
        Assert.EndsWith("/messages", provider.Sent[0].Uri.AbsolutePath);
        Assert.EndsWith("/chat/completions", provider.Sent[1].Uri.AbsolutePath);
    }

    private static InferenceRequest Request(string offering = "claude") =>
        new(offering, "compose", "You write briefs.", "EU payments", "idem-1");

    private static AnthropicMessagesInferenceGateway Gateway(FakeProvider provider, string baseUrl = "https://api.anthropic.com/v1") =>
        new(
            new Dictionary<string, ProviderConnection>
            {
                ["claude"] = new(new Uri(baseUrl), "claude-sonnet-4-5", Key, adapter: InferenceAdapterKind.AnthropicMessages),
            },
            new HttpClient(provider));

    private sealed record SentRequest(HttpMethod Method, Uri Uri, string? ApiKey, string? AnthropicVersion, string Body);

    private sealed class FakeProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        private readonly List<SentRequest> _sent = [];

        public IReadOnlyList<SentRequest> Sent
        {
            get
            {
                lock (_sent)
                {
                    return [.. _sent];
                }
            }
        }

        public static FakeProvider Answering(HttpStatusCode status, string body) =>
            new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            string? apiKey = null;
            if (request.Headers.TryGetValues("x-api-key", out var keys))
            {
                apiKey = keys.FirstOrDefault();
            }

            string? version = null;
            if (request.Headers.TryGetValues("anthropic-version", out var versions))
            {
                version = versions.FirstOrDefault();
            }

            lock (_sent)
            {
                _sent.Add(new SentRequest(request.Method, request.RequestUri!, apiKey, version, body));
            }

            return await answer(request, cancellationToken);
        }
    }
}
