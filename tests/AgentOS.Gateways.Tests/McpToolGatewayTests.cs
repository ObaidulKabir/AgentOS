using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentOS.Gateways.Tools;

namespace AgentOS.Gateways.Tests;

public class McpToolGatewayTests
{
    private static readonly Uri Endpoint = new("https://mcp.example.test/mcp");

    [Fact]
    public async Task ACallRunsTheNamedToolWithItsArgumentsAndReturnsItsText()
    {
        var server = new FakeMcpServer();
        await using var gateway = Gateway(server);

        var outcome = await gateway.InvokeAsync("Search", "k1", Args(("q", "EU payments")));

        Assert.Equal(200, outcome.Status);
        Assert.Equal("EU payments rules [c1].", outcome.Body);
        Assert.Equal("search_index", server.ToolName);
        Assert.Equal("EU payments", JsonNode.Parse(server.ToolArguments!)!["q"]!.GetValue<string>());
    }

    [Fact]
    public async Task OneSessionServesEveryCallOfTheRun()
    {
        var server = new FakeMcpServer();
        await using var gateway = Gateway(server);

        await gateway.InvokeAsync("Search", "k1", Args(("q", "one")));
        await gateway.InvokeAsync("Search", "k2", Args(("q", "two")));

        Assert.Equal(1, server.Methods.Count(method => method == "server/discover"));
        Assert.Equal(2, server.Methods.Count(method => method == "tools/call"));
    }

    [Fact]
    public async Task AToolErrorIsAnAnsweredOutcomeNotAnException()
    {
        var server = new FakeMcpServer(toolText: "index unavailable", isError: true);
        await using var gateway = Gateway(server);

        var outcome = await gateway.InvokeAsync("Search", "k1", Args(("q", "x")));

        Assert.Equal(500, outcome.Status);
        Assert.Equal("index unavailable", outcome.Body);
    }

    [Fact]
    public async Task TheKeyTravelsInTheAuthorizationHeaderOnly()
    {
        var server = new FakeMcpServer();
        await using var gateway = new McpToolGateway(
            new Dictionary<string, McpToolBinding> { ["Search"] = new("Search", "read.external", Endpoint, "search_index") },
            new HttpClient(server),
            new Dictionary<string, string> { ["Search"] = "mcp-key" });

        await gateway.InvokeAsync("Search", "k1", Args(("q", "x")));

        Assert.Equal("Bearer mcp-key", server.Authorization);
        Assert.DoesNotContain("mcp-key", Endpoint.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnboundCapabilityIsRefusedBeforeAnySessionIsOpened()
    {
        var server = new FakeMcpServer();
        await using var gateway = Gateway(server);

        await Assert.ThrowsAsync<ToolRefusedException>(() => gateway.InvokeAsync("Email", "k1", Args()));

        Assert.Empty(server.Methods);
    }

    [Fact]
    public async Task AFailureAfterTheCallIsSentIsAnUnknownOutcome()
    {
        var server = new FakeMcpServer(failToolCall: true);
        await using var gateway = Gateway(server);

        await Assert.ThrowsAsync<ToolOutcomeUnknownException>(() => gateway.InvokeAsync("Search", "k1", Args(("q", "x"))));
    }

    [Fact]
    public void AnInsecureServerAddressIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new McpToolBinding("Search", "read.external", new Uri("http://mcp.example.test/mcp"), "search_index"));
    }

    [Fact]
    public async Task ARoutedGatewaySendsEachCapabilityToItsOwnGateway()
    {
        var server = new FakeMcpServer();
        await using var mcp = Gateway(server);
        var routed = new RoutedToolGateway(new Dictionary<string, IToolGateway> { ["Search"] = mcp });

        var outcome = await routed.InvokeAsync("Search", "k1", Args(("q", "x")));

        Assert.Equal(200, outcome.Status);
        await Assert.ThrowsAsync<ToolRefusedException>(() => routed.InvokeAsync("Email", "k2", Args()));
    }

    [Fact]
    public async Task TwoToolsOnOneServerEachSendTheirOwnKey()
    {
        var server = new FakeMcpServer();
        await using var gateway = new McpToolGateway(
            new Dictionary<string, McpToolBinding>
            {
                ["A"] = new("A", "read.external", Endpoint, "a_tool"),
                ["B"] = new("B", "read.external", Endpoint, "b_tool"),
            },
            new HttpClient(server),
            new Dictionary<string, string> { ["A"] = "key-a", ["B"] = "key-b" });

        await gateway.InvokeAsync("A", "k1", Args(("q", "x")));
        var seenByA = server.Authorization;
        await gateway.InvokeAsync("B", "k2", Args(("q", "x")));

        Assert.Equal("Bearer key-a", seenByA);
        Assert.Equal("Bearer key-b", server.Authorization);
        Assert.Equal(2, server.Methods.Count(method => method == "server/discover"));
    }

    private static McpToolGateway Gateway(FakeMcpServer server) =>
        new(new Dictionary<string, McpToolBinding> { ["Search"] = new("Search", "read.external", Endpoint, "search_index") }, new HttpClient(server));

    private static Dictionary<string, JsonNode?> Args(params (string Name, string Value)[] values) =>
        values.ToDictionary(pair => pair.Name, pair => (JsonNode?)JsonValue.Create(pair.Value), StringComparer.Ordinal);

    /// <summary>
    /// A fake MCP server over Streamable HTTP: it answers the handshake and tool calls as JSON-RPC, records what it was sent,
    /// and can answer a tool call with an error result or fail to answer it.
    /// </summary>
    private sealed class FakeMcpServer(string toolText = "EU payments rules [c1].", bool isError = false, bool failToolCall = false) : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        public string? Authorization { get; private set; }

        public string? ToolName { get; private set; }

        public string? ToolArguments { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Method != HttpMethod.Post || body.Length == 0)
            {
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            var message = JsonNode.Parse(body)!.AsObject();
            var method = message["method"]!.GetValue<string>();
            Methods.Add(method);
            if (method == "notifications/initialized")
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (method == "tools/call" && failToolCall)
            {
                throw new HttpRequestException("connection reset");
            }

            var result = method switch
            {
                // The client first discovers the server's versions and capabilities (protocol 2025+ draft).
                "server/discover" => new JsonObject
                {
                    ["supportedVersions"] = new JsonArray("2025-11-25", "2025-06-18"),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                },
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = message["params"]!["protocolVersion"]!.DeepClone(),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                },
                "tools/call" => ToolResult(message),
                _ => new JsonObject(),
            };
            var reply = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = result }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (method == "initialize")
            {
                reply.Headers.Add("Mcp-Session-Id", "session-1");
            }

            return reply;
        }

        private JsonObject ToolResult(JsonObject message)
        {
            var parameters = message["params"]!.AsObject();
            ToolName = parameters["name"]!.GetValue<string>();
            ToolArguments = parameters["arguments"]?.ToJsonString() ?? "{}";
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = toolText }),
                ["isError"] = isError,
            };
        }
    }
}
