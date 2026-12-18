using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentOS.Client;

/// <summary>An application's registration with an OpenID Connect issuer. Deliberately not a record, so printing it shows no secret.</summary>
public sealed class ClientCredentials
{
    /// <summary>The issuer's URL, as its metadata states it.</summary>
    public required Uri Issuer { get; init; }

    public required string ClientId { get; init; }

    public required string ClientSecret { get; init; }

    /// <summary>Scopes to ask for, separated by spaces, when the issuer needs any.</summary>
    public string? Scope { get; init; }

    /// <summary>The audience to ask for, for issuers that take it as a parameter.</summary>
    public string? Audience { get; init; }

    /// <summary>How long before its expiry a token is replaced, but never more than half of its lifetime.</summary>
    public TimeSpan RefreshBefore { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Gets tokens with the client credentials grant from the token endpoint the issuer's metadata names, and replaces each
/// before it expires. One request runs at a time, however many callers wait. Tokens are kept in memory only.
/// </summary>
public sealed class ClientCredentialsTokenProvider : ITokenProvider, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly ClientCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private IssuerMetadata? _metadata;
    private volatile CachedToken? _cached;

    /// <param name="http">Sends the requests to the issuer. It is not disposed here.</param>
    /// <param name="credentials">The application's registration with the issuer.</param>
    /// <param name="time">The clock expiry is measured by; the system's when omitted.</param>
    public ClientCredentialsTokenProvider(HttpClient http, ClientCredentials credentials, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentials.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentials.ClientSecret);
        SecureTransport.Require(credentials.Issuer, "The issuer");
        _http = http;
        _credentials = credentials;
        _time = time ?? TimeProvider.System;
    }

    public async ValueTask<string> GetTokenAsync(string? rejectedToken, CancellationToken cancellationToken)
    {
        if (Usable(rejectedToken) is { } ready)
        {
            return ready;
        }

        await _refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may have replaced it while this one waited.
            if (Usable(rejectedToken) is { } replaced)
            {
                return replaced;
            }

            var fresh = await RequestAsync(cancellationToken).ConfigureAwait(false);
            _cached = fresh;
            return fresh.Value;
        }
        finally
        {
            _refreshing.Release();
        }
    }

    public void Dispose() => _refreshing.Dispose();

    private string? Usable(string? rejected) =>
        _cached is { } token && token.Value != rejected && _time.GetUtcNow() < token.RefreshAt ? token.Value : null;

    private async Task<CachedToken> RequestAsync(CancellationToken cancellationToken)
    {
        var metadata = _metadata ??= await DiscoverAsync(cancellationToken).ConfigureAwait(false);
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (!string.IsNullOrWhiteSpace(_credentials.Scope))
        {
            form["scope"] = _credentials.Scope;
        }

        if (!string.IsNullOrWhiteSpace(_credentials.Audience))
        {
            form["audience"] = _credentials.Audience;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint);
        if (metadata.AuthMethods is { } methods && !methods.Contains("client_secret_basic") && methods.Contains("client_secret_post"))
        {
            form["client_id"] = _credentials.ClientId;
            form["client_secret"] = _credentials.ClientSecret;
        }
        else
        {
            // RFC 6749 section 2.3.1: each part is form-encoded before the two are joined.
            var pair = WebUtility.UrlEncode(_credentials.ClientId) + ":" + WebUtility.UrlEncode(_credentials.ClientSecret);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        }

        request.Content = new FormUrlEncodedContent(form);
        var asked = _time.GetUtcNow();
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        ThrowIfUnavailable(response);
        var answer = await ReadAsync<TokenAnswer>(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = answer?.Error is { Length: > 0 and <= 64 } error ? ", " + error : "";
            throw new AgentOsTokenException($"The issuer refused the client credentials ({(int)response.StatusCode}{code}).");
        }

        if (answer is not { AccessToken.Length: > 0 } || !string.Equals(answer.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentOsTokenException("The issuer's token endpoint did not return a bearer token.");
        }

        // Without a lifetime there is no telling when it expires, so it serves this request only.
        var lifetime = TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn ?? 0));
        var margin = _credentials.RefreshBefore < lifetime / 2 ? _credentials.RefreshBefore : lifetime / 2;
        return new CachedToken(answer.AccessToken, lifetime == TimeSpan.Zero ? DateTimeOffset.MinValue : asked + lifetime - margin);
    }

    private async Task<IssuerMetadata> DiscoverAsync(CancellationToken cancellationToken)
    {
        var issuer = _credentials.Issuer.OriginalString.TrimEnd('/');
        using var response = await _http.GetAsync(new Uri(issuer + "/.well-known/openid-configuration"), cancellationToken).ConfigureAwait(false);
        ThrowIfUnavailable(response);
        var answer = await ReadAsync<MetadataAnswer>(response, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || answer is null)
        {
            throw new AgentOsTokenException($"The issuer's metadata could not be read ({(int)response.StatusCode}).");
        }

        if (answer.Issuer?.TrimEnd('/') != issuer)
        {
            throw new AgentOsTokenException("The metadata found at the issuer's URL is for another issuer.");
        }

        if (!Uri.TryCreate(answer.TokenEndpoint, UriKind.Absolute, out var endpoint) || !SecureTransport.IsSecure(endpoint))
        {
            throw new AgentOsTokenException("The issuer's metadata names no token endpoint that uses HTTPS.");
        }

        return new IssuerMetadata(endpoint, answer.AuthMethods);
    }

    /// <summary>A busy or failing issuer may answer later, so it is reported like a network failure, which callers may retry.</summary>
    private static void ThrowIfUnavailable(HttpResponseMessage response)
    {
        if (Transient.IsTransient(response.StatusCode))
        {
            throw new HttpRequestException($"The token issuer is unavailable ({(int)response.StatusCode}).", null, response.StatusCode);
        }
    }

    /// <summary>The answer, or null when it is not JSON. The parser's error can quote the body, so it is not passed on.</summary>
    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class CachedToken(string value, DateTimeOffset refreshAt)
    {
        public string Value { get; } = value;

        public DateTimeOffset RefreshAt { get; } = refreshAt;
    }

    private sealed record IssuerMetadata(Uri TokenEndpoint, IReadOnlyList<string>? AuthMethods);

    private sealed class MetadataAnswer
    {
        [JsonPropertyName("issuer")]
        public string? Issuer { get; init; }

        [JsonPropertyName("token_endpoint")]
        public string? TokenEndpoint { get; init; }

        [JsonPropertyName("token_endpoint_auth_methods_supported")]
        public IReadOnlyList<string>? AuthMethods { get; init; }
    }

    private sealed class TokenAnswer
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; init; }

        [JsonPropertyName("expires_in")]
        public double? ExpiresIn { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }
}
