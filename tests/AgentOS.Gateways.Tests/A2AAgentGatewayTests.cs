using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentOS.Gateways.Agents;

namespace AgentOS.Gateways.Tests;

/// <summary>The A2A agent gateway and the agents file, against a fake A2A agent (ADR-0055; AC-5, AC-9).</summary>
public class A2AAgentGatewayTests
{
    private static readonly Uri CardUrl = new("https://translator.example/.well-known/agent-card.json");
    private const string Key = "test-key-not-a-secret";

    private const string Card = """
        {"name":"Translator","description":"Translates text","version":"1.0.0",
         "supportedInterfaces":[{"url":"https://translator.example/a2a","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
         "capabilities":{},"defaultInputModes":["text/plain"],"defaultOutputModes":["text/plain"],
         "skills":[{"id":"translate","name":"Translate","description":"Translates text","tags":["language"]}]}
        """;

    [Fact]
    public async Task TheCardIsReadWithItsHashEndpointAndSkills()
    {
        var agent = new FakeAgent(Card);

        var card = await new A2AAgentGateway(agent.Client).ReadCardAsync(CardUrl);

        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Card))), card.Hash);
        Assert.Equal(new Uri("https://translator.example/a2a"), card.Endpoint);
        Assert.Equal(["translate"], card.SkillIds);
    }

    [Fact]
    public async Task AnyChangeToTheCardChangesItsHash()
    {
        var before = await new A2AAgentGateway(new FakeAgent(Card).Client).ReadCardAsync(CardUrl);
        var after = await new A2AAgentGateway(new FakeAgent(Card.Replace("1.0.0", "1.0.1", StringComparison.Ordinal)).Client).ReadCardAsync(CardUrl);

        Assert.NotEqual(before.Hash, after.Hash);
    }

    [Fact]
    public async Task TheMessageHoldsOnlyTheGoalAndTheDeclaredInputsAndTheKeyTravelsOnlyInTheHeader()
    {
        var agent = new FakeAgent(Card);
        var gateway = new A2AAgentGateway(agent.Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        var sent = await gateway.SendMessageAsync(
            card,
            new AgentMessage("exec-1/compose/1", "Translate the brief into Bangla.", [new DeclaredInput("brief", "EU payments are growing.")]),
            Key);

        Assert.Equal(new AgentSendResult("task-1", "TASK_STATE_SUBMITTED", null), sent);
        var request = agent.Requests.Last();
        Assert.Equal(new Uri("https://translator.example/a2a"), request.Uri);
        Assert.Equal("Bearer " + Key, request.Authorization);
        Assert.Equal("1.0", request.Version);
        Assert.DoesNotContain(Key, request.Body, StringComparison.Ordinal);

        var body = JsonNode.Parse(request.Body)!.AsObject();
        Assert.Equal(["jsonrpc", "id", "method", "params"], body.Select(property => property.Key));
        Assert.Equal("SendMessage", (string?)body["method"]);
        var message = body["params"]!["message"]!.AsObject();
        Assert.Equal(["messageId", "role", "parts"], message.Select(property => property.Key));
        Assert.Equal("ROLE_USER", (string?)message["role"]);
        Assert.Equal(
            ["Translate the brief into Bangla.", "brief: EU payments are growing."],
            message["parts"]!.AsArray().Select(part => (string?)part!["text"]));
    }

    [Fact]
    public async Task WithNoKeyNoAuthorizationIsSent()
    {
        var agent = new FakeAgent(Card);
        var gateway = new A2AAgentGateway(agent.Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        await gateway.SendMessageAsync(card, new AgentMessage("m-1", "Goal", []), null);

        Assert.Null(agent.Requests.Last().Authorization);
    }

    [Fact]
    public async Task AJsonRpcErrorIsReportedWithItsMessage()
    {
        var agent = new FakeAgent(Card, """{"jsonrpc":"2.0","id":"m-1","error":{"code":-32602,"message":"Invalid params"}}""");
        var gateway = new A2AAgentGateway(agent.Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        var failed = await Assert.ThrowsAsync<AgentGatewayException>(() => gateway.SendMessageAsync(card, new AgentMessage("m-1", "Goal", []), Key));

        Assert.Contains("Invalid params", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADirectReplyWithNoTaskIsReturnedAsText()
    {
        var agent = new FakeAgent(Card, """{"jsonrpc":"2.0","id":"m-1","result":{"message":{"messageId":"r-1","role":"ROLE_AGENT","parts":[{"text":"Done."}]}}}""");
        var gateway = new A2AAgentGateway(agent.Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        var sent = await gateway.SendMessageAsync(card, new AgentMessage("m-1", "Goal", []), null);

        Assert.Null(sent.TaskId);
        Assert.Null(sent.State);
        Assert.Equal("Done.", sent.ReplyText);
        var artifact = Assert.Single(sent.Artifacts!);
        Assert.Equal([new AgentArtifactPart("text", null, "Done.")], artifact.Parts);
    }

    [Fact]
    public async Task GetTaskParsesCompletedTextAndNonTextArtifacts()
    {
        const string reply = """
            {"jsonrpc":"2.0","id":"x","result":{"task":{
              "id":"task-9",
              "status":{"state":"TASK_STATE_COMPLETED"},
              "artifacts":[
                {"artifactId":"a-1","name":"brief","parts":[{"text":"Hello","mediaType":"text/plain"}]},
                {"artifactId":"a-2","name":"bin","parts":[{"file":{"uri":"https://translator.example/f.pdf"},"mediaType":"application/pdf"}]}
              ]
            }}}
            """;
        var gateway = new A2AAgentGateway(new FakeAgent(Card, reply).Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        var task = await gateway.GetTaskAsync(card, "task-9", Key);

        Assert.Equal("task-9", task.TaskId);
        Assert.Equal(A2ATaskStates.Completed, task.State);
        Assert.NotNull(task.Artifacts);
        Assert.Equal(2, task.Artifacts!.Count);
        Assert.Equal(new AgentArtifactPart("text", "text/plain", "Hello"), Assert.Single(task.Artifacts[0].Parts));
        Assert.Equal(new AgentArtifactPart("file", "application/pdf", null), Assert.Single(task.Artifacts[1].Parts));
    }

    [Theory]
    [InlineData("http://translator.example/a2a")]
    [InlineData("https://elsewhere.example/a2a")]
    public async Task ACardWhoseEndpointLeavesItsHostOrHttpsIsRefused(string endpoint)
    {
        var card = Card.Replace("https://translator.example/a2a", endpoint, StringComparison.Ordinal);

        await Assert.ThrowsAsync<AgentGatewayException>(() => new A2AAgentGateway(new FakeAgent(card).Client).ReadCardAsync(CardUrl));
    }

    [Fact]
    public async Task ACardWithNoJsonRpcInterfaceIsRefused()
    {
        var card = Card.Replace("\"JSONRPC\"", "\"GRPC\"", StringComparison.Ordinal);

        var refused = await Assert.ThrowsAsync<AgentGatewayException>(() => new A2AAgentGateway(new FakeAgent(card).Client).ReadCardAsync(CardUrl));

        Assert.Contains("JSON-RPC", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACardOverPlainHttpOffThisMachineIsNotRead()
    {
        var agent = new FakeAgent(Card);

        await Assert.ThrowsAsync<AgentGatewayException>(() => new A2AAgentGateway(agent.Client).ReadCardAsync(new Uri("http://translator.example/.well-known/agent-card.json")));
        Assert.Empty(agent.Requests);
    }

    [Fact]
    public void TheAgentsFileNamesEachAgentWithItsCardSkillPriceAndKeyVariable()
    {
        var agents = ExternalAgentsFile.Parse("""
            {"agents":[{"name":"Translator","card":"https://translator.example/.well-known/agent-card.json",
                        "skill":"translate","pricePerTaskUsd":0.40,"keyVariable":"TRANSLATOR_KEY"},
                       {"name":"Local","card":"http://localhost:7070/.well-known/agent-card.json","skill":"echo","pricePerTaskUsd":0.01}]}
            """);

        Assert.Equal(
            [
                new ExternalAgentEntry("Translator", CardUrl, "translate", 0.40m, "TRANSLATOR_KEY"),
                new ExternalAgentEntry("Local", new Uri("http://localhost:7070/.well-known/agent-card.json"), "echo", 0.01m, null),
            ],
            agents);
    }

    [Theory]
    [InlineData("""{"agents":[]}""", "names no agents")]
    [InlineData("""{"agents":[{"name":"A","card":"http://a.example/c","skill":"s","pricePerTaskUsd":1}]}""", "https")]
    [InlineData("""{"agents":[{"name":"A","card":"https://a.example/c","skill":"s","pricePerTaskUsd":0}]}""", "above 0")]
    [InlineData("""{"agents":[{"name":"A","card":"https://a.example/c","pricePerTaskUsd":1}]}""", "skill")]
    [InlineData("""{"agents":[{"name":"A","card":"https://a.example/c","skill":"s","pricePerTaskUsd":1,"keyVariable":"MY KEY"}]}""", "environment variable")]
    [InlineData("""{"agents":[{"name":"A","card":"https://a.example/c","skill":"s","pricePerTaskUsd":1},{"name":"A","card":"https://a.example/c","skill":"s","pricePerTaskUsd":1}]}""", "repeats")]
    [InlineData("not json", "not valid JSON")]
    public void AnUnusableAgentsFileIsRefusedNamingTheProblem(string json, string expected)
    {
        var refused = Assert.Throws<ExternalAgentsFileException>(() => ExternalAgentsFile.Parse(json));

        Assert.Contains(expected, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GetTask", """{"jsonrpc":"2.0","id":"x","result":{"id":"task-7","status":{"state":"TASK_STATE_WORKING"}}}""")]
    [InlineData("GetTask", """{"jsonrpc":"2.0","id":"x","result":{"task":{"id":"task-7","status":{"state":"TASK_STATE_WORKING"}}}}""")]
    [InlineData("CancelTask", """{"jsonrpc":"2.0","id":"x","result":{"id":"task-7","status":{"state":"TASK_STATE_WORKING"}}}""")]
    public async Task GetTaskAndCancelTaskNameTheTaskByIdAndReadItsState(string method, string reply)
    {
        var agent = new FakeAgent(Card, reply);
        var gateway = new A2AAgentGateway(agent.Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        var task = method == "GetTask"
            ? await gateway.GetTaskAsync(card, "task-7", Key)
            : await gateway.CancelTaskAsync(card, "task-7", Key);

        Assert.Equal(new AgentSendResult("task-7", "TASK_STATE_WORKING", null), task);
        var request = JsonNode.Parse(agent.Requests.Last().Body)!;
        Assert.Equal(method, (string?)request["method"]);
        Assert.Equal("task-7", (string?)request["params"]!["id"]);
        Assert.Equal("Bearer " + Key, agent.Requests.Last().Authorization);
        Assert.DoesNotContain(Key, agent.Requests.Last().Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnswerWithNoTaskIsRefused()
    {
        var gateway = new A2AAgentGateway(new FakeAgent(Card, """{"jsonrpc":"2.0","id":"x","result":{}}""").Client);
        var card = await gateway.ReadCardAsync(CardUrl);

        var refused = await Assert.ThrowsAsync<AgentGatewayException>(() => gateway.GetTaskAsync(card, "task-7", Key));

        Assert.True(refused.Definite);
        Assert.Contains("holds no task", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentThatAnswersWithAnErrorGivesADefiniteFailureAndALostConnectionDoesNot()
    {
        var answered = new A2AAgentGateway(new FakeAgent(Card, """{"jsonrpc":"2.0","id":"x","error":{"code":-32001,"message":"Task not found"}}""").Client);
        var card = await answered.ReadCardAsync(CardUrl);
        var lost = new A2AAgentGateway(new FakeAgent(Card, lose: true).Client);

        var definite = await Assert.ThrowsAsync<AgentGatewayException>(() => answered.GetTaskAsync(card, "task-7", Key));
        var unknown = await Assert.ThrowsAsync<AgentGatewayException>(() => lost.SendMessageAsync(card, new AgentMessage("m", "g", []), Key));

        Assert.True(definite.Definite);
        Assert.Contains("Task not found", definite.Message, StringComparison.Ordinal);
        Assert.False(unknown.Definite);
        Assert.DoesNotContain(Key, unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAgentsFileSaysWhetherAnAgentRecognisesAResentMessageAndHowItIsFollowed()
    {
        var agents = ExternalAgentsFile.Parse("""
            {"agents":[
              {"name":"A","card":"https://a.example/c","skill":"s","pricePerTaskUsd":1,"recognisesDuplicates":true,"pollSeconds":5,"timeLimitMinutes":30},
              {"name":"B","card":"https://b.example/c","skill":"s","pricePerTaskUsd":1}]}
            """);

        Assert.Equal((true, 5, 30), (agents[0].RecognisesDuplicates, agents[0].PollSeconds, agents[0].TimeLimitMinutes));
        Assert.Equal((false, ExternalAgentEntry.DefaultPollSeconds, ExternalAgentEntry.DefaultTimeLimitMinutes), (agents[1].RecognisesDuplicates, agents[1].PollSeconds, agents[1].TimeLimitMinutes));
    }

    [Theory]
    [InlineData("\"pollSeconds\":0", "pollSeconds")]
    [InlineData("\"timeLimitMinutes\":20000", "timeLimitMinutes")]
    public void APollOrTimeLimitOutOfRangeIsRefused(string field, string expected)
    {
        var refused = Assert.Throws<ExternalAgentsFileException>(() => ExternalAgentsFile.Parse(
            $$"""{"agents":[{"name":"A","card":"https://a.example/c","skill":"s","pricePerTaskUsd":1,{{field}}}]}"""));

        Assert.Contains(expected, refused.Message, StringComparison.Ordinal);
    }

    private sealed record Captured(Uri Uri, string? Authorization, string? Version, string Body);

    /// <summary>A fake A2A agent: it serves the card at its address and answers SendMessage with a submitted task, or a set reply.</summary>
    private sealed class FakeAgent(string card, string? reply = null, bool lose = false) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        public HttpClient Client => new(this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri == CardUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(card, Encoding.UTF8, "application/json") };
            }

            if (lose)
            {
                throw new HttpRequestException("The connection was reset.");
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Captured(
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues(A2AAgentGateway.VersionHeader, out var versions) ? versions.Single() : null,
                body));
            var answer = reply ?? """{"jsonrpc":"2.0","id":"x","result":{"task":{"id":"task-1","contextId":"ctx-1","status":{"state":"TASK_STATE_SUBMITTED"}}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
