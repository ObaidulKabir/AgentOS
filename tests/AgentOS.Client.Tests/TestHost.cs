using System.Net;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace AgentOS.Client.Tests;

/// <summary>
/// The real API host in token mode, trusting a <see cref="TestIssuer"/>. In tenant acme, "runner" may start and read, "starter"
/// may only start and "idle" is registered without a grant.
/// </summary>
internal sealed class TestHost : IAsyncDisposable
{
    public const string SummarizeApp = """
        module demo.summarize

        capability Summarize(text: Text) -> Text { effects none }

        agent Summarizer {
          role "You summarize the input."
          provides Summarize
          autonomy {
            allow call
            allow publish
          }
        }

        application SummarizeOnce {
          input text: Text
          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
          }
        }
        """;

    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);

    private readonly WebApplication _app;
    private readonly AdmissionPipeline _pipeline;
    private readonly List<IDisposable> _owned = [];

    private TestHost(WebApplication app, TestIssuer issuer, InMemoryExecutionStore store, AdmissionPipeline pipeline)
    {
        _app = app;
        Issuer = issuer;
        Store = store;
        _pipeline = pipeline;
        Url = new Uri(app.Urls.Single());
    }

    public TestIssuer Issuer { get; }

    public InMemoryExecutionStore Store { get; }

    public Uri Url { get; }

    /// <summary>With <paramref name="source"/>, the host runs that application; without, it only records starts.</summary>
    public static async Task<TestHost> Start(string? source = null, string? quality = null)
    {
        var issuer = await TestIssuer.Start();
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        static PrincipalId Id(string subject) => new("test:" + subject);
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["test"])],
            [
                new AccessPrincipal(Acme, Id("runner"), PrincipalKind.Service),
                new AccessPrincipal(Acme, Id("starter"), PrincipalKind.Service),
                new AccessPrincipal(Acme, Id("idle"), PrincipalKind.Service),
            ],
            [
                new Grant(Acme, Id("runner"), AdmissionActions.StartExecution),
                new Grant(Acme, Id("runner"), AdmissionActions.ReadExecution),
                new Grant(Acme, Id("starter"), AdmissionActions.StartExecution),
            ],
            []), DateTimeOffset.UtcNow);

        var configuration = new OpenIdConnectConfiguration { Issuer = issuer.Url };
        configuration.SigningKeys.Add(issuer.Key);
        var tokens = new TokenAuthenticator(
            [new TokenIssuer("test", issuer.Url, TestIssuer.Audience, TenantClaim: "tid")],
            _ => new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration));

        var store = new InMemoryExecutionStore();
        HostedApplication? hosted = null;
        var catalog = new AdmissionCatalog([Operator.Id], [new Grant(Acme, Operator.Id, AdmissionActions.CancelExecution)]);
        if (source is not null)
        {
            var compilation = Deployment.Compile(source, Acme, new Principal(new PrincipalId("aos-host"), CommandOrigin.System), [],
                quality is null ? null : QualitySetup.Parse(quality, _ => ""));
            var deployment = compilation.Deployment ?? throw new InvalidOperationException(compilation.Error);
            hosted = new HostedApplication(
                deployment, new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "a short summary" }), "pinned-1");
            catalog = deployment.Catalog;
        }

        var pipeline = new AdmissionPipeline(store, catalog.WithAccess(registry));
        var app = ExecutionApi.Create(store, pipeline, ApiAccess.Tokens(tokens, registry), listenUrl: "http://127.0.0.1:0", application: hosted);
        await app.StartAsync();
        return new TestHost(app, issuer, store, pipeline);
    }

    /// <summary>A client that signs in to the issuer as <paramref name="clientId"/>.</summary>
    public AgentOsClient Client(string clientId = "runner", HttpMessageHandler? handler = null, AgentOsClientOptions? options = null)
    {
        var provider = new ClientCredentialsTokenProvider(Own(new HttpClient()), new ClientCredentials
        {
            Issuer = new Uri(Issuer.Url),
            ClientId = clientId,
            ClientSecret = TestIssuer.Secret,
        });
        _owned.Add(provider);
        return Client(provider, handler, options);
    }

    public AgentOsClient Client(ITokenProvider tokens, HttpMessageHandler? handler = null, AgentOsClientOptions? options = null) =>
        new(Own(new HttpClient(handler ?? new HttpClientHandler()) { BaseAddress = Url }), tokens, options ?? Fast());

    /// <summary>Options that keep tests quick.</summary>
    public static AgentOsClientOptions Fast(int maxReconnects = 8, TimeSpan? idle = null) => new()
    {
        MaxReconnects = maxReconnects,
        ReconnectDelay = TimeSpan.FromMilliseconds(5),
        MaxReconnectDelay = TimeSpan.FromMilliseconds(20),
        IdleTimeout = idle ?? TimeSpan.FromMinutes(1),
    };

    /// <summary>Ends a recorded execution, as its operator would.</summary>
    public async Task CancelAsync(string executionId)
    {
        var id = new ExecutionId(executionId);
        var revision = (await Store.FindExecutionAsync(id))!.Revision;
        var cancelled = await _pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("cmd-cancel"), "cancel:" + executionId, CommandTypes.CancelExecution, 1, new SubjectRef(SubjectKinds.Execution, executionId),
            revision, Operator, Acme, id, new CorrelationId("corr-1"), null, new CancelExecutionPayload("done")));
        Assert.True(cancelled.Accepted, cancelled.Message);
    }

    public Task StopAsync() => _app.StopAsync(new CancellationToken(canceled: true));

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
        await Issuer.DisposeAsync();
    }

    private HttpClient Own(HttpClient client)
    {
        _owned.Add(client);
        return client;
    }
}

/// <summary>
/// Cuts the first event streams off in the middle of their second event, after <c>cuts</c> of which it passes the rest through.
/// </summary>
internal sealed class CuttingHandler(int cuts, bool abruptly) : DelegatingHandler(new HttpClientHandler())
{
    /// <summary>The Last-Event-ID of each stream opened; null for one without.</summary>
    public List<string?> Opened { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/events/stream", StringComparison.Ordinal))
        {
            return await base.SendAsync(request, cancellationToken);
        }

        // Noted before the answer, because the server sends no headers until it has an event.
        Opened.Add(request.Headers.TryGetValues("Last-Event-ID", out var last) ? last.Single() : null);
        var response = await base.SendAsync(request, cancellationToken);
        if (Opened.Count <= cuts)
        {
            var content = new StreamContent(new CutStream(await response.Content.ReadAsStreamAsync(cancellationToken), abruptly));
            content.Headers.ContentType = response.Content.Headers.ContentType;
            response.Content = content;
        }

        return response;
    }

    private sealed class CutStream(Stream inner, bool abruptly) : Stream
    {
        private const int IntoSecondEvent = 40;
        private byte _previous;
        private int _left = -1;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_left == 0)
            {
                return abruptly ? throw new IOException("The connection was reset.") : 0;
            }

            var read = await inner.ReadAsync(buffer[..1], cancellationToken);
            if (read == 1)
            {
                var current = buffer.Span[0];
                _left = _left > 0 ? _left - 1 : current == '\n' && _previous == '\n' ? IntoSecondEvent : -1;
                _previous = current;
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>Answers every request itself.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));

    public static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = System.Net.Http.Json.JsonContent.Create(body) };
}

internal sealed class StubTokens(params string[] tokens) : ITokenProvider
{
    private int _next;

    public List<string?> Rejected { get; } = [];

    public ValueTask<string> GetTokenAsync(string? rejectedToken, CancellationToken cancellationToken)
    {
        Rejected.Add(rejectedToken);
        if (rejectedToken is not null && rejectedToken == tokens[_next] && _next < tokens.Length - 1)
        {
            _next++;
        }

        return ValueTask.FromResult(tokens[_next]);
    }
}
