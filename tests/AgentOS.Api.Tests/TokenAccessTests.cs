using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace AgentOS.Api.Tests;

/// <summary>Callers authenticate with bearer tokens from a trusted issuer; the registry and grants decide the rest (ADR-0046).</summary>
public class TokenAccessTests
{
    private const string IssuerUrl = "https://login.test.example/realms/acme";
    private const string Audience = "agentos";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");
    private static readonly TokenIssuer Issuer = new("test", IssuerUrl, Audience, TenantClaim: "tid");

    [Fact]
    public async Task ATokenIdentifiesTheCallerAndTheHeadersAreIgnored()
    {
        await using var api = await TokenApi.Start();
        var client = api.Client(api.Token("alice"));
        client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, "other");
        client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "operator");

        var response = await client.PostAsJsonAsync("/v1/executions", Body("exec-1"), Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var started = Assert.Single(await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));
        Assert.Equal(new PrincipalId("test:alice"), started.Actor.Id);
        Assert.Equal(CommandOrigin.Human, started.Actor.Origin);
        Assert.Equal(Acme, (await api.Store.FindExecutionAsync(new ExecutionId("exec-1")))!.Tenant);
    }

    [Fact]
    public async Task AServicePrincipalActsAsAnApplication()
    {
        await using var api = await TokenApi.Start();

        var response = await api.Client(api.Token("bot")).PostAsJsonAsync("/v1/executions", Body("exec-1"), Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var started = Assert.Single(await api.Store.ExecutionEventsAsync(new ExecutionId("exec-1")));
        Assert.Equal(CommandOrigin.Application, started.Actor.Origin);
    }

    [Fact]
    public async Task ARequestWithoutATokenIsChallengedAndWritesNothing()
    {
        await using var api = await TokenApi.Start();
        var client = api.Client(token: null);
        client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, "acme");
        client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, "test:alice");

        var response = await client.PostAsJsonAsync("/v1/executions", Body("exec-1"), Json);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
    }

    public static TheoryData<string> InvalidTokens() => ["expired", "audience", "issuer", "key", "no-tenant", "symmetric", "garbage"];

    [Theory]
    [MemberData(nameof(InvalidTokens))]
    public async Task AnInvalidTokenIsUnauthorized(string flaw)
    {
        await using var api = await TokenApi.Start();

        var response = await api.Client(api.Flawed(flaw)).PostAsJsonAsync("/v1/executions", Body("exec-1"), Json);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.Single().ToString());
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
    }

    [Theory]
    [InlineData("zed", "acme")]
    [InlineData("alice", "nowhere")]
    [InlineData("alice", "closed")]
    public async Task AnUnregisteredCallerIsForbiddenWithOneAnswer(string subject, string tenant)
    {
        await using var api = await TokenApi.Start();

        var response = await api.Client(api.Token(subject, tenant)).PostAsJsonAsync("/v1/executions", Body("exec-1"), Json);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("not registered here", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ARegisteredCallerWithoutAGrantIsForbidden()
    {
        await using var api = await TokenApi.Start();

        var response = await api.Client(api.Token("bob")).PostAsJsonAsync("/v1/executions", Body("exec-1"), Json);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(await api.Store.FindExecutionAsync(new ExecutionId("exec-1")));
    }

    [Fact]
    public async Task ReadingAnExecutionNeedsTheReadRightAndStaysInItsTenant()
    {
        await using var api = await TokenApi.Start();
        Assert.Equal(HttpStatusCode.Created, (await api.Client(api.Token("alice")).PostAsJsonAsync("/v1/executions", Body("exec-1"), Json)).StatusCode);

        var reader = await api.Client(api.Token("alice")).GetAsync("/v1/executions/exec-1/events");
        var withoutRight = await api.Client(api.Token("bot")).GetAsync("/v1/executions/exec-1");
        var streamWithoutRight = await api.Client(api.Token("bot")).GetAsync("/v1/executions/exec-1/events/stream");
        var otherTenant = await api.Client(api.Token("olga", "other")).GetAsync("/v1/executions/exec-1");

        Assert.Equal(HttpStatusCode.OK, reader.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, withoutRight.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, streamWithoutRight.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
    }

    [Fact]
    public async Task ATokenSentOverPlainHttpFromAnotherMachineIsRefused()
    {
        var keys = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" };
        var access = ApiAccess.Tokens(Authenticator(keys), await AccessRegistry.OpenAsync(new InMemoryAccessStore()));
        var remote = Context(IPAddress.Parse("203.0.113.7"), "Bearer " + Sign(keys, "alice", "acme"));

        var check = await access.CheckAsync(remote);

        Assert.Null(check.Caller);
        Assert.Equal(StatusCodes.Status400BadRequest, check.Status);
        Assert.Contains("only over HTTPS", check.Message);
    }

    [Fact]
    public async Task TheLocalHeaderModeServesThisMachineOnly()
    {
        var access = ApiAccess.LocalHeaders();
        var local = Context(IPAddress.Loopback, authorization: null);
        var remote = Context(IPAddress.Parse("203.0.113.7"), authorization: null);

        var fromHere = await access.CheckAsync(local);
        var fromElsewhere = await access.CheckAsync(remote);

        Assert.Equal(new PrincipalId("operator"), fromHere.Caller!.Principal.Id);
        Assert.Null(fromElsewhere.Caller);
        Assert.Equal(StatusCodes.Status401Unauthorized, fromElsewhere.Status);
        var everywhere = Assert.Throws<InvalidOperationException>(() =>
            ExecutionApi.Create(new InMemoryExecutionStore(), new AdmissionPipeline(new InMemoryExecutionStore(), new AdmissionCatalog([], [])), access, listenUrl: "http://0.0.0.0:0"));
        Assert.Contains("this machine only", everywhere.Message);
    }

    [Theory]
    [InlineData("""{"issuers":[{"alias":"Corp","url":"https://id.example","audience":"a","tenant":"acme"}]}""", "lowercase letters")]
    [InlineData("""{"issuers":[{"alias":"corp","url":"http://id.example","audience":"a","tenant":"acme"}]}""", "must use https")]
    [InlineData("""{"issuers":[{"alias":"corp","url":"https://id.example","audience":"a"}]}""", "exactly one of")]
    [InlineData("""{"issuers":[{"alias":"corp","url":"https://id.example","audience":"a","tenant":"acme","roles":"x"}]}""", "must be an object with only")]
    [InlineData("""{"issuers":[{"alias":"corp","url":"https://id.example","audience":"a","tenant":"acme"},{"alias":"corp","url":"https://id2.example","audience":"a","tenant":"acme"}]}""", "two issuers share 'corp'")]
    public void AnIssuersFileThatCannotBeTrustedIsRefused(string json, string reason)
    {
        var refused = Assert.Throws<TokenIssuerException>(() => TokenIssuerFile.Parse(json));

        Assert.Contains(reason, refused.Message);
    }

    private static StartExecutionRequest Body(string execution) => new("start:" + execution, execution, "summarize", "corr-" + execution, "cmd-" + execution);

    private static DefaultHttpContext Context(IPAddress remote, string? authorization)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote;
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Request.Scheme = "http";
        context.Request.Headers[ExecutionApi.TenantHeader] = "acme";
        context.Request.Headers[ExecutionApi.PrincipalHeader] = "operator";
        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        return context;
    }

    private static TokenAuthenticator Authenticator(SecurityKey key)
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = IssuerUrl };
        configuration.SigningKeys.Add(key);
        return new TokenAuthenticator([Issuer], _ => new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration));
    }

    private static string Sign(
        SecurityKey key, string subject, string? tenant, string issuer = IssuerUrl, string audience = Audience, DateTime? expires = null, string algorithm = SecurityAlgorithms.RsaSha256)
    {
        var claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = subject };
        if (tenant is not null)
        {
            claims["tid"] = tenant;
        }

        var now = DateTime.UtcNow;
        var until = expires ?? now.AddMinutes(10);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            NotBefore = until < now ? until.AddMinutes(-20) : now.AddMinutes(-1),
            IssuedAt = until < now ? until.AddMinutes(-20) : now.AddMinutes(-1),
            Expires = until,
            SigningCredentials = new SigningCredentials(key, algorithm),
        });
    }

    private sealed class TokenApi : IAsyncDisposable
    {
        private readonly RsaSecurityKey _key;
        private readonly List<HttpClient> _clients = [];

        private TokenApi(WebApplication app, InMemoryExecutionStore store, RsaSecurityKey key)
        {
            App = app;
            Store = store;
            _key = key;
        }

        public WebApplication App { get; }

        public InMemoryExecutionStore Store { get; }

        /// <summary>
        /// Tenants acme and other trust issuer "test"; tenant closed trusts another issuer. In acme, alice may start and read,
        /// bot is a service that may only start, and bob holds nothing; olga is in other.
        /// </summary>
        public static async Task<TokenApi> Start()
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            PrincipalId Id(string subject) => new("test:" + subject);
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["test"]), new AccessTenant(Other, ["test"]), new AccessTenant(new TenantId("closed"), ["elsewhere"])],
                [
                    new AccessPrincipal(Acme, Id("alice"), PrincipalKind.Human),
                    new AccessPrincipal(Acme, Id("bot"), PrincipalKind.Service),
                    new AccessPrincipal(Acme, Id("bob"), PrincipalKind.Human),
                    new AccessPrincipal(Other, Id("olga"), PrincipalKind.Human),
                    new AccessPrincipal(new TenantId("closed"), Id("alice"), PrincipalKind.Human),
                ],
                [
                    new Grant(Acme, Id("alice"), AdmissionActions.StartExecution),
                    new Grant(Acme, Id("alice"), AdmissionActions.ReadExecution),
                    new Grant(Acme, Id("bot"), AdmissionActions.StartExecution),
                    new Grant(Other, Id("olga"), AdmissionActions.ReadExecution),
                ],
                []), DateTimeOffset.UtcNow);
            var key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" };
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, new AdmissionCatalog([], []).WithAccess(registry));
            var app = ExecutionApi.Create(store, pipeline, ApiAccess.Tokens(Authenticator(key), registry), listenUrl: "http://127.0.0.1:0");
            await app.StartAsync();
            return new TokenApi(app, store, key);
        }

        public string Token(string subject, string tenant = "acme") => Sign(_key, subject, tenant);

        public string Flawed(string flaw) => flaw switch
        {
            "expired" => Sign(_key, "alice", "acme", expires: DateTime.UtcNow.AddMinutes(-10)),
            "audience" => Sign(_key, "alice", "acme", audience: "someone-else"),
            "issuer" => Sign(_key, "alice", "acme", issuer: "https://login.test.example/realms/other"),
            "key" => Sign(new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" }, "alice", "acme"),
            "no-tenant" => Sign(_key, "alice", tenant: null),
            "symmetric" => Sign(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = "k1" }, "alice", "acme", algorithm: SecurityAlgorithms.HmacSha256),
            "garbage" => "not-a-token",
            _ => throw new ArgumentOutOfRangeException(nameof(flaw)),
        };

        public HttpClient Client(string? token)
        {
            var client = new HttpClient { BaseAddress = new Uri(App.Urls.Single()) };
            if (token is not null)
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            _clients.Add(client);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }

            await App.StopAsync();
            await App.DisposeAsync();
        }
    }
}
