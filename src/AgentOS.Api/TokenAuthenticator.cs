using System.Text.Json;
using System.Text.RegularExpressions;
using AgentOS.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace AgentOS.Api;

/// <summary>
/// An OpenID Connect issuer this host trusts (ADR-0046). <see cref="Url"/> is the issuer identifier its tokens carry as
/// <c>iss</c>; its keys are found through its metadata. A caller's tenant is either <see cref="Tenant"/> for every token, or
/// the value of <see cref="TenantClaim"/>.
/// </summary>
public sealed record TokenIssuer(string Alias, string Url, string Audience, string? Tenant = null, string? TenantClaim = null);

public sealed class TokenIssuerException(string message) : Exception(message);

/// <summary>The identity a valid token proves: who, from which issuer, in which tenant. Never what the caller may do.</summary>
public sealed record TokenIdentity(TokenIssuer Issuer, string Subject, TenantId Tenant)
{
    /// <summary>The principal id, <c>&lt;issuer alias&gt;:&lt;sub&gt;</c>, so two issuers never name the same principal.</summary>
    public PrincipalId Principal => new(Issuer.Alias + ":" + Subject);
}

/// <summary>Reads the issuers file: <c>{ "issuers": [{ "alias", "url", "audience", "tenant" | "tenantClaim" }] }</c>.</summary>
public static partial class TokenIssuerFile
{
    public static IReadOnlyList<TokenIssuer> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new TokenIssuerException($"the issuers file is not valid JSON: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("issuers", out var list) || list.ValueKind != JsonValueKind.Array
            || root.EnumerateObject().Count() != 1)
        {
            throw new TokenIssuerException("the issuers file needs exactly one field, \"issuers\", a list");
        }

        var issuers = list.EnumerateArray().Select((item, index) => Issuer(item, $"issuers[{index}]")).ToList();
        var repeated = issuers.GroupBy(issuer => issuer.Alias).FirstOrDefault(group => group.Count() > 1)
            ?? issuers.GroupBy(issuer => issuer.Url).FirstOrDefault(group => group.Count() > 1);
        return repeated is null ? issuers : throw new TokenIssuerException($"two issuers share '{repeated.Key}'");
    }

    private static TokenIssuer Issuer(JsonElement item, string where)
    {
        string[] allowed = ["alias", "url", "audience", "tenant", "tenantClaim"];
        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(field => !allowed.Contains(field.Name)))
        {
            throw new TokenIssuerException($"{where} must be an object with only {string.Join(", ", allowed)}");
        }

        string? Text(string name) =>
            item.TryGetProperty(name, out var value)
                ? value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                    ? value.GetString()!.Trim()
                    : throw new TokenIssuerException($"{where} needs \"{name}\" as text")
                : null;

        var alias = Text("alias") ?? throw new TokenIssuerException($"{where} needs an \"alias\"");
        var url = Text("url") ?? throw new TokenIssuerException($"{where} needs a \"url\", the issuer identifier its tokens carry");
        var audience = Text("audience") ?? throw new TokenIssuerException($"{where} needs an \"audience\"");
        var tenant = Text("tenant");
        var tenantClaim = Text("tenantClaim");
        if (!AliasPattern().IsMatch(alias))
        {
            throw new TokenIssuerException($"{where} has the alias '{alias}'; an alias is lowercase letters, digits and hyphens");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new TokenIssuerException($"{where} has a url that must use https, or http on this machine only");
        }

        return (tenant is null) == (tenantClaim is null)
            ? throw new TokenIssuerException($"{where} needs exactly one of \"tenant\" and \"tenantClaim\"")
            : new TokenIssuer(alias, url, audience, tenant, tenantClaim);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex AliasPattern();
}

/// <summary>
/// Verifies bearer tokens from the issuers this host trusts (ADR-0046): the signature with the issuer's published keys, the
/// issuer, the audience, and the expiry with at most two minutes of clock difference. Only asymmetric signatures are accepted.
/// A token is never stored or logged.
/// </summary>
public sealed class TokenAuthenticator
{
    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly JsonWebTokenHandler _handler = new();
    private readonly IReadOnlyList<(TokenIssuer Issuer, IConfigurationManager<OpenIdConnectConfiguration> Keys)> _issuers;

    /// <param name="keys">Where each issuer's keys come from; by default its OpenID Connect metadata, fetched and refreshed.</param>
    public TokenAuthenticator(IEnumerable<TokenIssuer> issuers, Func<TokenIssuer, IConfigurationManager<OpenIdConnectConfiguration>>? keys = null)
    {
        ArgumentNullException.ThrowIfNull(issuers);
        keys ??= Metadata;
        _issuers = issuers.Select(issuer => (issuer, keys(issuer))).ToList();
    }

    public IReadOnlyList<TokenIssuer> Issuers => _issuers.Select(entry => entry.Issuer).ToList();

    /// <summary>The identity <paramref name="token"/> proves, or null when it proves none.</summary>
    public async Task<TokenIdentity?> AuthenticateAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token) || !_handler.CanReadToken(token))
        {
            return null;
        }

        string issuerUrl;
        try
        {
            issuerUrl = _handler.ReadJsonWebToken(token).Issuer;
        }
        catch (ArgumentException)
        {
            return null;
        }

        // The issuer named before validation only chooses which keys to try; validation then checks it.
        var (issuer, keys) = _issuers.FirstOrDefault(entry => entry.Issuer.Url == issuerUrl);
        if (issuer is null)
        {
            return null;
        }

        var result = await ValidateAsync(token, issuer, keys, cancellationToken).ConfigureAwait(false);
        if (result is { IsValid: false, Exception: SecurityTokenSignatureKeyNotFoundException })
        {
            // The issuer may have rotated its keys since they were fetched.
            keys.RequestRefresh();
            result = await ValidateAsync(token, issuer, keys, cancellationToken).ConfigureAwait(false);
        }

        if (result is not { IsValid: true }
            || !result.Claims.TryGetValue(JwtRegisteredClaimNames.Sub, out var sub) || sub is not string subject || string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var tenant = issuer.Tenant
            ?? (result.Claims.TryGetValue(issuer.TenantClaim!, out var claimed) && claimed is string named && !string.IsNullOrWhiteSpace(named) ? named : null);
        return tenant is null ? null : new TokenIdentity(issuer, subject, new TenantId(tenant));
    }

    private async Task<TokenValidationResult?> ValidateAsync(
        string token, TokenIssuer issuer, IConfigurationManager<OpenIdConnectConfiguration> keys, CancellationToken cancellationToken)
    {
        OpenIdConnectConfiguration configuration;
        try
        {
            configuration = await keys.GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            return null;
        }

        return await _handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = issuer.Url,
            ValidAudience = issuer.Audience,
            IssuerSigningKeys = configuration.SigningKeys,
            ValidAlgorithms = Algorithms,
            ClockSkew = TimeSpan.FromMinutes(2),
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
        }).ConfigureAwait(false);
    }

    private static ConfigurationManager<OpenIdConnectConfiguration> Metadata(TokenIssuer issuer) =>
        new(
            issuer.Url.TrimEnd('/') + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = !new Uri(issuer.Url).IsLoopback });
}
