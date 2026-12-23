using System.Net;
using System.Text;
using System.Text.Json;
using AgentOS.Gateways.Inference;

namespace AgentOS.Gateways.Tests;

/// <summary>
/// The OpenAI-compatible and Anthropic Messages adapters stream for real (ADR-0057; DevWeave AOS-W-STREAM-PROVIDER-ADAPTERS).
/// Each stream is a recorded provider answer held here, replayed by a fake handler: no network and no paid calls.
/// </summary>
public class ProviderStreamingTests
{
    private const string Key = "sk-test-0123456789abcdef";

    // OpenRouter-style: a comment line while the model thinks, text in three chunks, usage on a last chunk with no choices.
    private const string OpenAiTextStream = """
        : OPENROUTER PROCESSING

        data: {"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":null}]}

        data: {"id":"c1","choices":[{"index":0,"delta":{"content":"The market "},"finish_reason":null}]}

        data: {"id":"c1","choices":[{"index":0,"delta":{"content":"grew "},"finish_reason":null}]}

        data: {"id":"c1","choices":[{"index":0,"delta":{"content":"four percent."},"finish_reason":"stop"}]}

        data: {"id":"c1","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":500}}

        data: [DONE]


        """;

    private const string OpenAiTextBody =
        """{"id":"c1","choices":[{"index":0,"message":{"role":"assistant","content":"The market grew four percent."},"finish_reason":"stop"}],"usage":{"prompt_tokens":1000,"completion_tokens":500}}""";

    // Two tool calls, their arguments in parts, interleaved by index.
    private const string OpenAiToolStream = """
        data: {"choices":[{"index":0,"delta":{"role":"assistant","content":"Checking. "}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_a","type":"function","function":{"name":"fetch","arguments":""}}]}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"call_b","type":"function","function":{"name":"search","arguments":"{\"q\":"}}]}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"url\":\"https://x.test\"}"}}]}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"function":{"arguments":"\"eu\"}"}}]}}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":40,"completion_tokens":12}}

        data: [DONE]


        """;

    private const string OpenAiToolBody =
        """{"choices":[{"message":{"content":"Checking. ","tool_calls":[{"id":"call_a","type":"function","function":{"name":"fetch","arguments":"{\"url\":\"https://x.test\"}"}},{"id":"call_b","type":"function","function":{"name":"search","arguments":"{\"q\":\"eu\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":40,"completion_tokens":12}}""";

    private const string AnthropicTextStream = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","content":[],"stop_reason":null,"usage":{"input_tokens":1000,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: ping
        data: {"type":"ping"}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"The market "}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"grew four percent."}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":500}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    private const string AnthropicTextBody =
        """{"type":"message","content":[{"type":"text","text":"The market grew four percent."}],"stop_reason":"end_turn","usage":{"input_tokens":1000,"output_tokens":500}}""";

    private const string AnthropicToolStream = """
        event: message_start
        data: {"type":"message_start","message":{"usage":{"input_tokens":40,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Checking. "}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_a","name":"fetch","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"url\": \"https"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"://x.test\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":12}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    private const string AnthropicToolBody =
        """{"content":[{"type":"text","text":"Checking. "},{"type":"tool_use","id":"toolu_a","name":"fetch","input":{"url":"https://x.test"}}],"stop_reason":"tool_use","usage":{"input_tokens":40,"output_tokens":12}}""";

    private static readonly TokenPrice Price = new(0.15m, 0.90m);

    [Fact]
    public async Task OpenAiTextArrivesInPartsAndEqualsTheSameAnswerWithoutStreaming()
    {
        // AC-1.
        var parts = new List<string>();
        var streamed = await OpenAi(Provider.Streaming(OpenAiTextStream), out var provider).StreamAsync(Request(), parts.Add);
        var plain = await OpenAi(Provider.Plain(OpenAiTextBody), out _).CompleteAsync(Request());

        Assert.Equal(["The market ", "grew ", "four percent."], parts);
        Assert.Equal(plain, streamed);
        Assert.Equal(0.0006m, streamed.CostUsd);
        using var sent = JsonDocument.Parse(Assert.Single(provider.Sent).Body);
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(sent.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("text/event-stream", Assert.Single(provider.Sent).Accept);
    }

    [Fact]
    public async Task OpenAiToolCallsSentInPartsEqualTheSameTurnWithoutStreamingAndTheirArgumentsAreNotReported()
    {
        // AC-1, tool turns; ADR-0057 decision 3.
        var parts = new List<string>();
        var streamed = await OpenAi(Provider.Streaming(OpenAiToolStream), out _).StreamTurnAsync(Turn(), parts.Add);
        var plain = await OpenAi(Provider.Plain(OpenAiToolBody), out _).CompleteTurnAsync(Turn());

        Assert.Equal(["Checking. "], parts);
        Assert.Equal(plain.Content, streamed.Content);
        Assert.Equal(plain.ToolCalls, streamed.ToolCalls);
        Assert.Equal(2, streamed.ToolCalls.Count);
        Assert.Equal((plain.CostUsd, plain.InputTokens, plain.OutputTokens), (streamed.CostUsd, streamed.InputTokens, streamed.OutputTokens));
    }

    [Fact]
    public async Task AnthropicTextArrivesInPartsAndEqualsTheSameAnswerWithoutStreaming()
    {
        // AC-1.
        var parts = new List<string>();
        var streamed = await Anthropic(Provider.Streaming(AnthropicTextStream), out var provider).StreamAsync(Request(), parts.Add);
        var plain = await Anthropic(Provider.Plain(AnthropicTextBody), out _).CompleteAsync(Request());

        Assert.Equal(["The market ", "grew four percent."], parts);
        Assert.Equal(plain, streamed);
        Assert.Equal(1000, streamed.InputTokens);
        Assert.Equal(500, streamed.OutputTokens);
        using var sent = JsonDocument.Parse(Assert.Single(provider.Sent).Body);
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task AnthropicToolInputSentInPartsEqualsTheSameTurnWithoutStreaming()
    {
        // AC-1, tool turns.
        var parts = new List<string>();
        var streamed = await Anthropic(Provider.Streaming(AnthropicToolStream), out _).StreamTurnAsync(Turn(), parts.Add);
        var plain = await Anthropic(Provider.Plain(AnthropicToolBody), out _).CompleteTurnAsync(Turn());

        Assert.Equal(["Checking. "], parts);
        Assert.Equal(plain.Content, streamed.Content);
        var call = Assert.Single(streamed.ToolCalls);
        Assert.Equal(("toolu_a", "fetch"), (call.Id, call.Name));
        Assert.Equal("https://x.test", JsonDocument.Parse(call.ArgumentsJson).RootElement.GetProperty("url").GetString());
        Assert.Equal(JsonDocument.Parse(Assert.Single(plain.ToolCalls).ArgumentsJson).RootElement.GetRawText(), JsonDocument.Parse(call.ArgumentsJson).RootElement.GetRawText());
        Assert.Equal((plain.CostUsd, plain.InputTokens, plain.OutputTokens), (streamed.CostUsd, streamed.InputTokens, streamed.OutputTokens));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task AStreamCutMidAnswerFailsAsATransportFailureAndReturnsNothingPartial(string adapter)
    {
        // AC-2: the stream stops after some text, with no end marker.
        var cut = adapter == "openai"
            ? OpenAiTextStream[..OpenAiTextStream.IndexOf("four percent", StringComparison.Ordinal)].TrimEnd() + "\"}}]}\n\n"
            : AnthropicTextStream[..AnthropicTextStream.IndexOf("event: content_block_stop", StringComparison.Ordinal)];
        var parts = new List<string>();
        IInferenceGateway gateway = adapter == "openai" ? OpenAi(Provider.Streaming(cut), out _) : Anthropic(Provider.Streaming(cut), out _);

        var failure = await Assert.ThrowsAsync<InferenceException>(() => gateway.StreamAsync(Request(), parts.Add));

        Assert.True(failure.IsTransportFailure);
        Assert.Contains("broke off", failure.Message, StringComparison.Ordinal);
        Assert.NotEmpty(parts);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task AConnectionLostMidStreamIsATransportFailure(string adapter)
    {
        // AC-2.
        var stream = adapter == "openai" ? OpenAiTextStream : AnthropicTextStream;
        IInferenceGateway gateway = adapter == "openai" ? OpenAi(Provider.Breaking(stream), out _) : Anthropic(Provider.Breaking(stream), out _);

        var failure = await Assert.ThrowsAsync<InferenceException>(() => gateway.StreamAsync(Request(), _ => { }));

        Assert.True(failure.IsTransportFailure);
    }

    [Fact]
    public async Task AnErrorChunkFromOpenRouterIsATransportFailureWithTheKeyRedacted()
    {
        var stream = """
            data: {"choices":[{"index":0,"delta":{"content":"Half"}}]}

            data: {"error":{"code":502,"message":"Upstream failed for sk-test-0123456789abcdef"}}


            """;

        var failure = await Assert.ThrowsAsync<InferenceException>(() => OpenAi(Provider.Streaming(stream), out _).StreamAsync(Request(), _ => { }));

        Assert.True(failure.IsTransportFailure);
        Assert.Contains("Upstream failed", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("overloaded_error", true)]
    [InlineData("invalid_request_error", false)]
    public async Task AnAnthropicErrorEventFailsTheCallAndOnlyOverloadMovesTheFallbackChain(string type, bool transport)
    {
        var stream = AnthropicTextStream[..AnthropicTextStream.IndexOf("event: content_block_stop", StringComparison.Ordinal)]
            + "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"" + type + "\",\"message\":\"Overloaded\"}}\n\n";

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Anthropic(Provider.Streaming(stream), out _).StreamAsync(Request(), _ => { }));

        Assert.Equal(transport, failure.IsTransportFailure);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task AStreamedAnswerCutOffAtItsOutputLimitFailsAsWithoutStreaming(string adapter)
    {
        var stream = adapter == "openai"
            ? OpenAiTextStream.Replace("\"finish_reason\":\"stop\"", "\"finish_reason\":\"length\"", StringComparison.Ordinal)
            : AnthropicTextStream.Replace("\"stop_reason\":\"end_turn\"", "\"stop_reason\":\"max_tokens\"", StringComparison.Ordinal);
        IInferenceGateway gateway = adapter == "openai" ? OpenAi(Provider.Streaming(stream), out _) : Anthropic(Provider.Streaming(stream), out _);

        var failure = await Assert.ThrowsAsync<InferenceException>(() => gateway.StreamAsync(Request(), _ => { }));

        Assert.False(failure.IsTransportFailure);
        Assert.Contains("cut off at its output limit", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task AnOfferingWhoseProviderRefusesStreamingStillCompletesAndIsNotAskedToStreamAgain(string adapter)
    {
        // AC-4.
        var plain = adapter == "openai" ? OpenAiTextBody : AnthropicTextBody;
        var provider = Provider.Refusing(plain);
        IInferenceGateway gateway = adapter == "openai" ? OpenAi(provider) : Anthropic(provider);
        var parts = new List<string>();

        var first = await gateway.StreamAsync(Request(), parts.Add);
        var second = await gateway.StreamAsync(Request(), parts.Add);

        Assert.Equal("The market grew four percent.", first.Content);
        Assert.Equal(first, second);
        Assert.Equal(["The market grew four percent.", "The market grew four percent."], parts);
        Assert.Equal([true, false, false], provider.Sent.Select(sent => sent.Body.Contains("\"stream\":true", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task AProviderThatIgnoresStreamAndAnswersWithAPlainBodyStillCompletesAndReportsTheTextOnce()
    {
        // AC-4: a server that does not know 'stream' answers JSON.
        var parts = new List<string>();

        var response = await OpenAi(Provider.Plain(OpenAiTextBody), out _).StreamAsync(Request(), parts.Add);

        Assert.Equal(["The market grew four percent."], parts);
        Assert.Equal("The market grew four percent.", response.Content);
    }

    [Fact]
    public async Task AnAuthenticationFailureOnAStreamedCallIsNotTakenForARefusalToStream()
    {
        var provider = new Provider(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":{"message":"Invalid key for stream"}}""", Encoding.UTF8, "application/json"),
        });

        var failure = await Assert.ThrowsAsync<InferenceException>(() => OpenAi(provider).StreamAsync(Request(), _ => { }));

        Assert.Contains("401", failure.Message, StringComparison.Ordinal);
        Assert.Single(provider.Sent);
    }

    private static InferenceRequest Request() => new("brief", "brief", "You write briefs.", "EU payments", "key-1");

    private static TurnRequest Turn() => new("brief", [new TurnMessage("user", "hi")], []);

    private static OpenAiCompatibleInferenceGateway OpenAi(Provider provider, out Provider sent)
    {
        sent = provider;
        return OpenAi(provider);
    }

    private static OpenAiCompatibleInferenceGateway OpenAi(Provider provider) =>
        new(new Dictionary<string, ProviderConnection> { ["brief"] = new(new Uri("https://openrouter.ai/api/v1"), "m", Key, Price) }, new HttpClient(provider));

    private static AnthropicMessagesInferenceGateway Anthropic(Provider provider, out Provider sent)
    {
        sent = provider;
        return Anthropic(provider);
    }

    private static AnthropicMessagesInferenceGateway Anthropic(Provider provider) =>
        new(new Dictionary<string, ProviderConnection>
        {
            ["brief"] = new(new Uri("https://api.anthropic.com/v1"), "claude-haiku-5-5", Key, Price, InferenceAdapterKind.AnthropicMessages),
        }, new HttpClient(provider));

    private sealed record Sent(string Body, string? Accept);

    /// <summary>Replays a recorded answer and keeps what was sent.</summary>
    private sealed class Provider(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private readonly List<Sent> _sent = [];

        public IReadOnlyList<Sent> Sent => _sent;

        public static Provider Streaming(string events) => new(_ => EventStream(new MemoryStream(Encoding.UTF8.GetBytes(Normalize(events)))));

        public static Provider Plain(string body) => new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        /// <summary>Sends the first half of the stream, then the connection drops.</summary>
        public static Provider Breaking(string events) =>
            new(_ =>
            {
                var bytes = Encoding.UTF8.GetBytes(Normalize(events));
                return EventStream(new BreakingStream(bytes[..(bytes.Length / 2)]));
            });

        /// <summary>Refuses 'stream' with a 400, as some proxies do, and answers plainly without it.</summary>
        public static Provider Refusing(string body) =>
            new(sent => sent.Contains("\"stream\":true", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Streaming is not supported for this model."}}""", Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            _sent.Add(new Sent(body, request.Headers.Accept.FirstOrDefault()?.MediaType));
            return answer(body);
        }

        private static string Normalize(string events) => events.Replace("\r\n", "\n", StringComparison.Ordinal);

        private static HttpResponseMessage EventStream(Stream stream)
        {
            var content = new StreamContent(stream);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    /// <summary>Reads its bytes, then fails the way a dropped connection does.</summary>
    private sealed class BreakingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => Fail(base.Read(buffer, offset, count));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Fail(await base.ReadAsync(buffer, offset, count, cancellationToken));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Fail(await base.ReadAsync(buffer, cancellationToken));

        private static int Fail(int read) => read > 0 ? read : throw new IOException("The connection was reset.");
    }
}
