using System.Net;
using System.Text;
using System.Text.Json;
using AgentOS.Gateways.Inference;

namespace AgentOS.Gateways.Tests;

public class OpenAiCompatibleInferenceGatewayTests
{
    private const string Key = "sk-test-0123456789abcdef";
    private const string Completion = """{"id":"c1","choices":[{"index":0,"message":{"role":"assistant","content":"A short brief."}}]}""";

    [Theory]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("https://openrouter.ai/api/v1/")]
    public async Task SendsTheInstructionAndInputToChatCompletionsWithTheKey(string baseUrl)
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, Completion);
        var gateway = Gateway(provider, baseUrl);

        var response = await gateway.CompleteAsync(Request());

        Assert.Equal(new InferenceResponse("brief", "A short brief."), response);
        var sent = Assert.Single(provider.Sent);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", sent.Uri.AbsoluteUri);
        Assert.Equal("Bearer " + Key, sent.Authorization);
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Equal("openai/gpt-4o-mini", body.RootElement.GetProperty("model").GetString());
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(new[] { "system", "user" }, messages.Select(m => m.GetProperty("role").GetString()!).ToArray());
        Assert.Equal("You write briefs.", messages[0].GetProperty("content").GetString());
        Assert.Equal("EU payments", messages[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(""","usage":{"prompt_tokens":1000,"completion_tokens":500}""", "0.0006")]
    [InlineData(""","usage":{"prompt_tokens":1000}""", null)]
    [InlineData("", null)]
    public async Task ReportsTheCostFromTheProvidersTokenCountsAndTheConfiguredPrice(string usage, string? cost)
    {
        var body = """{"choices":[{"message":{"content":"A short brief."}}]""" + usage + "}";
        var connection = new ProviderConnection(new Uri("https://x.test/v1"), "m", Key, new TokenPrice(0.15m, 0.90m));
        var gateway = new OpenAiCompatibleInferenceGateway(
            new Dictionary<string, ProviderConnection> { ["brief"] = connection },
            new HttpClient(FakeProvider.Answering(HttpStatusCode.OK, body)));

        var response = await gateway.CompleteAsync(Request());

        Assert.Equal(cost is null ? null : decimal.Parse(cost, System.Globalization.CultureInfo.InvariantCulture), response.CostUsd);
    }

    [Theory]
    [InlineData("https://openrouter.ai/api/v1", "max_tokens")]
    [InlineData("https://api.openai.com/v1", "max_completion_tokens")]
    [InlineData("https://acme.openai.azure.com/openai/v1", "max_completion_tokens")]
    public async Task SendsTheOutputLimitOnBothKindsOfCall(string baseUrl, string field)
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, Completion);
        var gateway = LimitedGateway(provider, baseUrl, 16000);

        await gateway.CompleteAsync(Request());
        await gateway.CompleteTurnAsync(new TurnRequest("brief", [new TurnMessage("user", "hi")], []));

        Assert.Equal(2, provider.Sent.Count);
        Assert.All(provider.Sent, sent =>
        {
            using var body = JsonDocument.Parse(sent.Body);
            Assert.Equal(16000, body.RootElement.GetProperty(field).GetInt32());
        });
    }

    [Fact]
    public async Task SendsNoOutputLimitWhenNoneIsConfigured()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, Completion);

        await Gateway(provider).CompleteAsync(Request());

        Assert.DoesNotContain("max_", Assert.Single(provider.Sent).Body);
    }

    [Theory]
    [InlineData("low")]
    [InlineData(null)]
    public async Task SendsTheReasoningEffortOnBothKindsOfCallOnlyWhenConfigured(string? effort)
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, Completion);
        var connection = new ProviderConnection(new Uri("https://x.test/v1"), "m", Key, reasoningEffort: effort);
        var gateway = new OpenAiCompatibleInferenceGateway(new Dictionary<string, ProviderConnection> { ["brief"] = connection }, new HttpClient(provider));

        await gateway.CompleteAsync(Request());
        await gateway.CompleteTurnAsync(new TurnRequest("brief", [new TurnMessage("user", "hi")], []));

        Assert.Equal(2, provider.Sent.Count);
        Assert.All(provider.Sent, sent =>
        {
            using var body = JsonDocument.Parse(sent.Body);
            Assert.Equal(effort, body.RootElement.TryGetProperty("reasoning_effort", out var value) ? value.GetString() : null);
        });
    }

    [Fact]
    public async Task AnAnswerCutOffAtItsLimitIsAFailedCallAndNotATransportFailure()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, """{"choices":[{"finish_reason":"length","message":{"content":"Half a bri"}}]}""");
        var gateway = LimitedGateway(provider, "https://x.test/v1", 10);

        var plain = await Assert.ThrowsAsync<InferenceException>(() => gateway.CompleteAsync(Request()));
        var turn = await Assert.ThrowsAsync<InferenceException>(
            () => gateway.CompleteTurnAsync(new TurnRequest("brief", [new TurnMessage("user", "hi")], [])));

        Assert.Equal("Offering 'brief' was cut off at its output limit of 10 tokens; set a higher \"maxOutputTokens\" for it in the providers file.", plain.Message);
        Assert.Equal(plain.Message, turn.Message);
        Assert.False(plain.IsTransportFailure);
    }

    private static OpenAiCompatibleInferenceGateway LimitedGateway(FakeProvider provider, string baseUrl, int limit) =>
        new(new Dictionary<string, ProviderConnection> { ["brief"] = new(new Uri(baseUrl), "m", Key, maxOutputTokens: limit) }, new HttpClient(provider));

    [Fact]
    public async Task AnOfferingWithoutAConnectionFailsWithoutCallingAnyProvider()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, Completion);

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request("unknown")));

        Assert.Equal("No provider connection for offering 'unknown'.", failure.Message);
        Assert.Empty(provider.Sent);
    }

    [Fact]
    public async Task AProviderErrorSaysWhatTheProviderSaidButNeverTheKey()
    {
        var provider = FakeProvider.Answering(
            HttpStatusCode.Unauthorized, $$$"""{"error":{"message":"Incorrect API key provided: {{{Key}}}","type":"invalid_request_error"}}""");

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.Equal("Offering 'brief' failed: the provider answered 401: Incorrect API key provided: [redacted].", failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task ALongErrorBodyIsShortened()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.InternalServerError, new string('x', 5000));

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.StartsWith("Offering 'brief' failed: the provider answered 500: xxx", failure.Message);
        Assert.True(failure.Message.Length < 400, failure.Message);
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[]}}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":"   "}}]}""")]
    public async Task ASuccessWithoutTextIsAFailedCall(string body)
    {
        var failure = await Assert.ThrowsAsync<InferenceException>(
            () => Gateway(FakeProvider.Answering(HttpStatusCode.OK, body)).CompleteAsync(Request()));

        Assert.Equal("Offering 'brief' returned no text.", failure.Message);
    }

    [Fact]
    public async Task AnErrorReturnedWithStatus200IsReportedWithItsMessage()
    {
        var provider = FakeProvider.Answering(HttpStatusCode.OK, """{"error":{"message":"Provider overloaded","code":502}}""");

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.Equal("Offering 'brief' returned no text: Provider overloaded.", failure.Message);
    }

    [Fact]
    public async Task AnAnswerThatIsNotJsonIsAFailedCall()
    {
        var failure = await Assert.ThrowsAsync<InferenceException>(
            () => Gateway(FakeProvider.Answering(HttpStatusCode.OK, "<html>gateway</html>")).CompleteAsync(Request()));

        Assert.Equal("Offering 'brief' answered with something other than a chat completion.", failure.Message);
    }

    [Fact]
    public async Task AnUnreachableProviderIsAFailedCallTheRunCanResumeFrom()
    {
        var provider = new FakeProvider((_, _) => throw new HttpRequestException("No such host is known."));

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.Equal("Offering 'brief' could not be reached: No such host is known.", failure.Message);
    }

    [Fact]
    public async Task ATimeoutIsAFailedCallNotACancellation()
    {
        var provider = new FakeProvider((_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));

        var failure = await Assert.ThrowsAsync<InferenceException>(() => Gateway(provider).CompleteAsync(Request()));

        Assert.Equal("Offering 'brief' timed out.", failure.Message);
    }

    [Fact]
    public async Task TheCallersCancellationIsNotTurnedIntoAFailure()
    {
        using var cancel = new CancellationTokenSource();
        var provider = new FakeProvider((_, token) =>
        {
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Gateway(provider).CompleteAsync(Request(), cancel.Token));
    }

    [Fact]
    public async Task ConcurrentCallsAreIndependent()
    {
        var provider = new FakeProvider(async (request, _) =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            var input = JsonDocument.Parse(body).RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
            var answer = JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = "echo " + input } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        });
        var gateway = Gateway(provider);

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            gateway.CompleteAsync(new InferenceRequest("brief", "w" + i, "You write briefs.", "input " + i, "k" + i))));

        Assert.Equal(Enumerable.Range(0, 20).Select(i => "echo input " + i), answers.Select(a => a.Content));
    }

    [Theory]
    [InlineData("http://openrouter.ai/api/v1")]
    [InlineData("ftp://openrouter.ai/api/v1")]
    public void AKeyIsNeverSentOverPlainHttpToAnotherMachine(string baseUrl)
    {
        Assert.Throws<ArgumentException>(() => new ProviderConnection(new Uri(baseUrl), "m", Key));
    }

    [Theory]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://127.0.0.1:8000/v1")]
    public void PlainHttpIsAllowedOnThisMachine(string baseUrl)
    {
        var connection = new ProviderConnection(new Uri(baseUrl), "llama3", Key);

        Assert.Equal("llama3", connection.ModelId);
    }

    [Fact]
    public void AConnectionNeverPrintsItsKey()
    {
        var connection = new ProviderConnection(new Uri("https://openrouter.ai/api/v1"), "openai/gpt-4o-mini", Key);

        Assert.DoesNotContain(Key, connection.ToString());
    }

    private static InferenceRequest Request(string offering = "brief") =>
        new(offering, "compose", "You write briefs.", "EU payments", "idem-1");

    private static OpenAiCompatibleInferenceGateway Gateway(FakeProvider provider, string baseUrl = "https://openrouter.ai/api/v1") =>
        new(new Dictionary<string, ProviderConnection> { ["brief"] = new(new Uri(baseUrl), "openai/gpt-4o-mini", Key) }, new HttpClient(provider));

    private sealed record SentRequest(HttpMethod Method, Uri Uri, string? Authorization, string Body);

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
            lock (_sent)
            {
                _sent.Add(new SentRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            }

            return await answer(request, cancellationToken);
        }
    }
}
