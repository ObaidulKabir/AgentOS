using Microsoft.AspNetCore.Http;

namespace AgentOS.Client.Tests;

/// <summary>Tokens from an OpenID Connect issuer with client credentials (AOS-REQ-CLIENT-SDK AC-3).</summary>
public class ClientCredentialsTokenProviderTests
{
    [Theory]
    [InlineData("client_secret_basic")]
    [InlineData("client_secret_post")]
    public async Task ATokenIsFetchedOnceAndKept(string method)
    {
        await using var issuer = await TestIssuer.Start();
        issuer.AuthMethod = method;
        using var http = new HttpClient();
        using var provider = Provider(issuer, http);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => provider.GetTokenAsync(null, default).AsTask()));

        Assert.Single(tokens.Distinct());
        Assert.Equal(1, issuer.TokenRequests);
    }

    [Fact]
    public async Task ATokenIsReplacedBeforeItExpires()
    {
        await using var issuer = await TestIssuer.Start();
        using var http = new HttpClient();
        var clock = new Clock();
        using var provider = Provider(issuer, http, clock);

        var first = await provider.GetTokenAsync(null, default);
        clock.Now += TimeSpan.FromSeconds(600 - 61);
        var kept = await provider.GetTokenAsync(null, default);
        clock.Now += TimeSpan.FromSeconds(2);
        var replaced = await provider.GetTokenAsync(null, default);

        Assert.Equal(first, kept);
        Assert.NotEqual(first, replaced);
    }

    [Fact]
    public async Task AShortLivedTokenIsStillUsedForHalfItsLife()
    {
        await using var issuer = await TestIssuer.Start();
        issuer.ExpiresIn = 30;
        using var http = new HttpClient();
        var clock = new Clock();
        using var provider = Provider(issuer, http, clock);

        var first = await provider.GetTokenAsync(null, default);
        clock.Now += TimeSpan.FromSeconds(14);
        Assert.Equal(first, await provider.GetTokenAsync(null, default));
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.NotEqual(first, await provider.GetTokenAsync(null, default));
    }

    [Fact]
    public async Task ATokenWithoutALifetimeIsNotKept()
    {
        await using var issuer = await TestIssuer.Start();
        issuer.ExpiresIn = null;
        using var http = new HttpClient();
        using var provider = Provider(issuer, http);

        Assert.NotEqual(await provider.GetTokenAsync(null, default), await provider.GetTokenAsync(null, default));
    }

    [Fact]
    public async Task ARejectedTokenIsReplacedOnceForAllItsHolders()
    {
        await using var issuer = await TestIssuer.Start();
        using var http = new HttpClient();
        using var provider = Provider(issuer, http);
        var rejected = await provider.GetTokenAsync(null, default);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => provider.GetTokenAsync(rejected, default).AsTask()));

        Assert.NotEqual(rejected, Assert.Single(tokens.Distinct()));
        Assert.Equal(2, issuer.TokenRequests);
    }

    [Fact]
    public async Task ARefusalNamesTheIssuersCodeAndNoSecret()
    {
        await using var issuer = await TestIssuer.Start();
        using var http = new HttpClient();
        using var provider = Provider(issuer, http, secret: "wrong-secret");

        var refused = await Assert.ThrowsAsync<AgentOsTokenException>(() => provider.GetTokenAsync(null, default).AsTask());

        Assert.Contains("invalid_client", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-secret", refused.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"access_token":"leaky-token","token_type":"Bearer","expires_in":oops}""")]
    [InlineData("""{"access_token":"leaky-token","token_type":"mac"}""")]
    public async Task AnAnswerThatIsNotABearerTokenIsRefusedWithoutQuotingIt(string body)
    {
        await using var issuer = await TestIssuer.Start();
        issuer.Answer = () => Results.Text(body, "application/json");
        using var http = new HttpClient();
        using var provider = Provider(issuer, http);

        var refused = await Assert.ThrowsAsync<AgentOsTokenException>(() => provider.GetTokenAsync(null, default).AsTask());

        Assert.DoesNotContain("leaky-token", refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnavailableIssuerIsANetworkFailureAndTheNextRequestTriesAgain()
    {
        await using var issuer = await TestIssuer.Start();
        issuer.Answer = () => Results.StatusCode(503);
        using var http = new HttpClient();
        using var provider = Provider(issuer, http);

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetTokenAsync(null, default).AsTask());
        issuer.Answer = null;

        Assert.NotEmpty(await provider.GetTokenAsync(null, default));
    }

    [Fact]
    public async Task MetadataOfAnotherIssuerOrAnInsecureTokenEndpointIsRefused()
    {
        await using var issuer = await TestIssuer.Start();
        using var http = new HttpClient();

        issuer.StatedIssuer = "https://id.example";
        using var other = Provider(issuer, http);
        Assert.Contains("another issuer", (await Assert.ThrowsAsync<AgentOsTokenException>(() => other.GetTokenAsync(null, default).AsTask())).Message);

        issuer.StatedIssuer = null;
        issuer.StatedTokenEndpoint = "http://id.example/token";
        using var insecure = Provider(issuer, http);
        Assert.Contains("HTTPS", (await Assert.ThrowsAsync<AgentOsTokenException>(() => insecure.GetTokenAsync(null, default).AsTask())).Message);
        Assert.Equal(0, issuer.TokenRequests);
    }

    private static ClientCredentialsTokenProvider Provider(TestIssuer issuer, HttpClient http, TimeProvider? clock = null, string secret = TestIssuer.Secret) =>
        new(http, new ClientCredentials { Issuer = new Uri(issuer.Url), ClientId = "runner", ClientSecret = secret }, clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
