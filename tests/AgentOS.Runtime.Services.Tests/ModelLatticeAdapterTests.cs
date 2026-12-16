using System.Net;
using System.Text;
using AgentOS.Gateways.Inference;
using AgentOS.Resources;

namespace AgentOS.Runtime.Services.Tests;

public class ModelLatticeAdapterTests
{
    private const string Offerings = """
        [
          {"id":"o1","model_id":"m1","provider_name":"OpenRouter","provider_model_name":"a/one","lifecycle":"generally_available",
           "limits":{"max_context_tokens":200000},"api_features":{"tool_calling":true},
           "connection":{"api_base_url":"https://openrouter.ai/api/v1","model_id":"a/one","auth_scheme":"Bearer token"}},
          {"id":"o2","model_id":"m1","provider_name":"Anthropic","provider_model_name":"two","lifecycle":"generally_available",
           "limits":{"max_context_tokens":200000},"api_features":{},
           "connection":{"api_base_url":"https://api.anthropic.com/v1","model_id":"two","auth_scheme":"x-api-key header"}}
        ]
        """;
    private const string Models = """[{"id":"m1","developer_id":"dev-a"}]""";
    private const string Prices = """
        [{"price_type":"input_token","unit":"per_1m_tokens","amount":0.5,"state":"known","currency":"USD","effective_to":null},
         {"price_type":"output_token","unit":"per_1m_tokens","amount":2,"state":"known","currency":"USD","effective_to":null}]
        """;
    private const string Selection = """
        {"offerings":{"OpenRouter/a/one":"advanced","Anthropic/two":"standard","OpenRouter/gone":"basic"},
         "apiKeyEnv":{"OpenRouter":"OPENROUTER_API_KEY","Anthropic":"ANTHROPIC_API_KEY"}}
        """;

    [Fact]
    public async Task TheSnapshotIsReadByBothSelectionAndTheGateway()
    {
        var snapshot = await ModelLatticeAdapter.SnapshotAsync(new HttpClient(new Lattice()), new Uri("https://lattice.test"), Selection);

        var offering = Assert.Single(OfferingCatalog.Parse(snapshot.Json).Offerings);
        Assert.Equal("OpenRouter/a/one", offering.Id);
        Assert.Equal("dev-a", offering.ModelFamily);
        Assert.Equal("advanced", offering.Tier);
        Assert.Equal(200_000, offering.ContextWindow);
        Assert.Equal(["toolUse"], offering.Capabilities);
        Assert.Equal(0.5m, offering.InputUsdPerMillion);
        var connection = ProviderConnections.Parse(snapshot.Json, _ => "key")["OpenRouter/a/one"];
        Assert.Equal(new TokenPrice(0.5m, 2m), connection.Price);
        Assert.Equal(2, snapshot.Skipped.Count);
        Assert.Contains(snapshot.Skipped, reason => reason.Contains("OpenAI-compatible"));
        Assert.Contains(snapshot.Skipped, reason => reason.Contains("not in ModelLattice"));
    }

    [Theory]
    [InlineData("""{"offerings":{"a/b":"best"},"apiKeyEnv":{}}""", "needs a tier")]
    [InlineData("""{"offerings":{}}""", "needs an \"offerings\" object")]
    public async Task ABadSelectionFileIsRefused(string selection, string expected)
    {
        var problem = await Assert.ThrowsAsync<OfferingCatalogException>(
            () => ModelLatticeAdapter.SnapshotAsync(new HttpClient(new Lattice()), new Uri("https://lattice.test"), selection));

        Assert.Contains(expected, problem.Message);
    }

    private sealed class Lattice : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path.EndsWith("/prices") ? Prices : path == "/v1/models" ? Models : Offerings;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
