using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentOS.Gateways.Tools;

namespace AgentOS.Gateways.Tests;

public class HttpToolGatewayTests
{
    private static readonly Uri Tool = new("https://search.example.test/v1");

    [Fact]
    public async Task AGetFillsThePathAndSendsTheRestAsQuery()
    {
        var lattice = new Recording(HttpStatusCode.OK, """{"hits":2}""");
        var gateway = Gateway(lattice, new HttpToolBinding("Search", "read.external", "GET", Tool, "/docs/{index}/search"));

        var outcome = await gateway.InvokeAsync("Search", "k1", Args(("index", "eu"), ("q", "payments rules")));

        Assert.True(outcome.Succeeded);
        Assert.Equal("""{"hits":2}""", outcome.Body);
        Assert.Equal(HttpMethod.Get, lattice.Last!.Method);
        Assert.Equal("https://search.example.test/v1/docs/eu/search?q=payments%20rules", lattice.Last.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task APostSendsTheArgumentsAsJsonAndTheIdempotencyKeyAsAHeader()
    {
        var lattice = new Recording(HttpStatusCode.Created, """{"id":"r1"}""");
        var gateway = Gateway(lattice, new HttpToolBinding("Publish", "write.external", "POST", Tool, "/briefs", "Idempotency-Key"));

        var outcome = await gateway.InvokeAsync("Publish", "exec1:step2:1", Args(("title", "EU payments")));

        Assert.Equal(201, outcome.Status);
        Assert.Equal("exec1:step2:1", lattice.Last!.Headers.GetValues("Idempotency-Key").Single());
        var body = JsonNode.Parse(lattice.LastBody)!.AsObject();
        Assert.Equal("EU payments", body["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnErrorAnswerIsARecordedOutcomeNotAnException()
    {
        var gateway = Gateway(new Recording(HttpStatusCode.TooManyRequests, "slow down"),
            new HttpToolBinding("Search", "read.external", "GET", Tool, "/search"));

        var outcome = await gateway.InvokeAsync("Search", "k1", Args(("q", "x")));

        Assert.False(outcome.Succeeded);
        Assert.Equal(429, outcome.Status);
        Assert.Equal("slow down", outcome.Body);
    }

    [Fact]
    public async Task ACallThatGetsNoAnswerIsReportedAsUnknownNotAsFailed()
    {
        var gateway = Gateway(new Recording(null), new HttpToolBinding("Publish", "write.external", "POST", Tool, "/briefs", "Idempotency-Key"));

        var problem = await Assert.ThrowsAsync<ToolOutcomeUnknownException>(() => gateway.InvokeAsync("Publish", "k1", Args(("title", "t"))));

        Assert.Contains("gave no answer", problem.Message);
    }

    [Fact]
    public async Task AnUnboundCapabilityIsRefusedBeforeAnythingIsSent()
    {
        var lattice = new Recording(HttpStatusCode.OK, "{}");
        var gateway = Gateway(lattice, new HttpToolBinding("Search", "read.external", "GET", Tool, "/search"));

        await Assert.ThrowsAsync<ToolRefusedException>(() => gateway.InvokeAsync("Email", "k1", Args()));

        Assert.Null(lattice.Last);
    }

    [Fact]
    public async Task AMissingPathArgumentIsRefusedBeforeAnythingIsSent()
    {
        var lattice = new Recording(HttpStatusCode.OK, "{}");
        var gateway = Gateway(lattice, new HttpToolBinding("Search", "read.external", "GET", Tool, "/docs/{index}/search"));

        var problem = await Assert.ThrowsAsync<ToolRefusedException>(() => gateway.InvokeAsync("Search", "k1", Args(("q", "x"))));

        Assert.Contains("'index'", problem.Message);
        Assert.Null(lattice.Last);
    }

    [Fact]
    public async Task TheKeyTravelsOnlyInTheAuthorizationHeader()
    {
        var lattice = new Recording(HttpStatusCode.OK, "{}");
        var gateway = new HttpToolGateway(
            new Dictionary<string, HttpToolBinding> { ["Search"] = new("Search", "read.external", "GET", Tool, "/search") },
            new HttpClient(lattice),
            new Dictionary<string, string> { ["Search"] = "tool-secret" });

        await gateway.InvokeAsync("Search", "k1", Args(("q", "x")));

        Assert.Equal("Bearer tool-secret", lattice.Last!.Headers.Authorization!.ToString());
        Assert.DoesNotContain("tool-secret", lattice.Last.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("wide.open")]
    [InlineData("")]
    public void AnUnknownEffectClassIsRefused(string effect)
    {
        Assert.Throws<ArgumentException>(() => new HttpToolBinding("Search", effect, "GET", Tool, "/search"));
    }

    [Theory]
    [InlineData("http://search.example.test/v1")]
    [InlineData("ftp://search.example.test/v1")]
    public void AToolAddressMustBeHttpsOrThisMachine(string address)
    {
        Assert.Throws<ArgumentException>(() => new HttpToolBinding("Search", "read.external", "GET", new Uri(address), "/search"));
    }

    [Fact]
    public void APathCannotNameAnotherHost()
    {
        Assert.Throws<ArgumentException>(() => new HttpToolBinding("Search", "read.external", "GET", Tool, "https://evil.example/steal"));
    }

    private static HttpToolGateway Gateway(HttpMessageHandler handler, HttpToolBinding binding) =>
        new(new Dictionary<string, HttpToolBinding> { [binding.Capability] = binding }, new HttpClient(handler));

    private static Dictionary<string, JsonNode?> Args(params (string Name, string Value)[] values) =>
        values.ToDictionary(pair => pair.Name, pair => (JsonNode?)JsonValue.Create(pair.Value), StringComparer.Ordinal);

    /// <summary>Answers every request with one status, or sends no answer at all when the status is null.</summary>
    private sealed class Recording(HttpStatusCode? status, string body = "") : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (status is null)
            {
                throw new HttpRequestException("connection reset");
            }

            return new HttpResponseMessage(status.Value) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
