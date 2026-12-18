using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentOS.Client.Tests;

/// <summary>An OpenID Connect issuer on this machine. Any client id with <see cref="Secret"/> gets a token whose subject is that id.</summary>
internal sealed class TestIssuer : IAsyncDisposable
{
    public const string Audience = "agentos";
    public const string Secret = "s3cret+with/odd:characters";

    private readonly WebApplication _app;
    private int _tokenRequests;

    private TestIssuer(WebApplication app) => _app = app;

    public RsaSecurityKey Key { get; } = new(RSA.Create(2048)) { KeyId = "k1" };

    public string Url => _app.Urls.Single();

    public int TokenRequests => _tokenRequests;

    /// <summary>The lifetime the issuer states; null leaves it out.</summary>
    public int? ExpiresIn { get; set; } = 600;

    public string AuthMethod { get; set; } = "client_secret_basic";

    /// <summary>What the metadata gives as its issuer, when not this one.</summary>
    public string? StatedIssuer { get; set; }

    public string? StatedTokenEndpoint { get; set; }

    /// <summary>Answers token requests instead of the issuer, when set.</summary>
    public Func<IResult>? Answer { get; set; }

    public static async Task<TestIssuer> Start()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        var issuer = new TestIssuer(app);
        app.MapGet("/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = issuer.StatedIssuer ?? issuer.Url,
            ["token_endpoint"] = issuer.StatedTokenEndpoint ?? issuer.Url + "/token",
            ["token_endpoint_auth_methods_supported"] = new[] { issuer.AuthMethod },
        }));
        app.MapPost("/token", issuer.TokenAsync);
        await app.StartAsync();
        return issuer;
    }

    public string Sign(string subject) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Url,
        Audience = Audience,
        Claims = new Dictionary<string, object> { ["sub"] = subject, ["tid"] = "acme", ["jti"] = Guid.NewGuid().ToString() },
        NotBefore = DateTime.UtcNow.AddMinutes(-1),
        Expires = DateTime.UtcNow.AddMinutes(10),
        SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.RsaSha256),
    });

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task<IResult> TokenAsync(HttpRequest request)
    {
        Interlocked.Increment(ref _tokenRequests);
        if (Answer is not null)
        {
            return Answer();
        }

        var form = await request.ReadFormAsync();
        string id, secret;
        if (AuthMethod == "client_secret_basic")
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.ToString()["Basic ".Length..])).Split(':');
            (id, secret) = (WebUtility.UrlDecode(pair[0]), WebUtility.UrlDecode(pair[1]));
        }
        else
        {
            (id, secret) = (form["client_id"].ToString(), form["client_secret"].ToString());
        }

        if (form["grant_type"] != "client_credentials" || secret != Secret)
        {
            return Results.Json(new { error = "invalid_client", error_description = "wrong secret " + secret }, statusCode: 401);
        }

        var answer = new Dictionary<string, object> { ["access_token"] = Sign(id), ["token_type"] = "Bearer" };
        if (ExpiresIn is { } seconds)
        {
            answer["expires_in"] = seconds;
        }

        return Results.Json(answer);
    }
}
