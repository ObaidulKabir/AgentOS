using System.Net;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Api.Tests;

/// <summary>
/// Health endpoints (AOS-REQ-SINGLE-MACHINE-TOPOLOGY AC-4) and the one-shot migrate command (ADR-0054).
/// </summary>
public class HealthAndMigrateTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task LiveAndReadyAnswer200WithoutATokenAndRevealNothing()
    {
        var store = new InMemoryExecutionStore();
        var tenant = new TenantId("secret-tenant");
        var caller = new PrincipalId("corp:secret-user");
        var catalog = new AdmissionCatalog(
            [caller],
            [new Grant(tenant, caller, AdmissionActions.StartExecution)]);
        var pipeline = new AdmissionPipeline(store, catalog);
        await pipeline.SubmitAsync(new CommandEnvelope(
            new CommandId("cmd-1"),
            "key-1",
            CommandTypes.StartExecution,
            AdmissionPipeline.SupportedTypeVersion,
            new SubjectRef(SubjectKinds.Execution, "secret-exec-42"),
            ExpectedRevision: null,
            new Principal(caller, CommandOrigin.Human),
            tenant,
            new ExecutionId("secret-exec-42"),
            new CorrelationId("corr-1"),
            CausationId: null,
            new StartExecutionPayload("SecretApp", "confidential input")));

        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        var access = ApiAccess.Tokens(new TokenAuthenticator([]), registry);
        await using var api = await RunningHealthApi.Start(store, pipeline, access);

        var live = await api.Client.GetAsync("/health/live");
        var liveBody = await live.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        AssertMinimalStatus(liveBody, "ok");
        AssertRevealsNothing(liveBody);

        var ready = await api.Client.GetAsync("/health/ready");
        var readyBody = await ready.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        AssertMinimalStatus(readyBody, "ok");
        AssertRevealsNothing(readyBody);
    }

    [Fact]
    public async Task ReadyAnswers503WhenStoreIsUnreachableWhileLiveStillAnswers200()
    {
        var store = new FailingExecutionStore();
        var pipeline = new AdmissionPipeline(store, ExecutionApi.LocalCatalog());
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        var access = ApiAccess.Tokens(new TokenAuthenticator([]), registry);
        await using var api = await RunningHealthApi.Start(store, pipeline, access);

        var live = await api.Client.GetAsync("/health/live");
        var liveBody = await live.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        AssertMinimalStatus(liveBody, "ok");

        var ready = await api.Client.GetAsync("/health/ready");
        var readyBody = await ready.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        AssertMinimalStatus(readyBody, "unavailable");
        Assert.DoesNotContain("Password=", readyBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("connection refused", readyBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadyUsesCustomReadinessCheckWhenProvided()
    {
        var reachable = true;
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, ExecutionApi.LocalCatalog());
        await using var api = await RunningHealthApi.Start(store, pipeline, ApiAccess.LocalHeaders(), _ => Task.FromResult(reachable));

        var ok = await api.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        reachable = false;
        var down = await api.Client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
    }

    [Fact]
    public async Task MigrateCommandAppliesOnceAndIsIdempotentOnSecondRun()
    {
        var runs = 0;
        Task<IReadOnlyList<string>> Apply(string connection, CancellationToken _)
        {
            runs++;
            IReadOnlyList<string> applied = runs == 1 ? ["0002_execution_log.sql", "0004_execution_input.sql"] : [];
            return Task.FromResult(applied);
        }

        Assert.True(MigrationCommand.IsMigrateInvocation(["migrate"]));
        Assert.False(MigrationCommand.IsMigrateInvocation([]));
        Assert.False(MigrationCommand.IsMigrateInvocation(["--urls", "http://localhost:8080"]));

        var out1 = new StringWriter();
        var err1 = new StringWriter();
        var code1 = await MigrationCommand.RunAsync([], "Host=postgres;Password=super-secret", out1, err1, Apply);
        Assert.Equal(0, code1);
        Assert.Contains("Applied 2 migration(s)", out1.ToString());
        Assert.Equal("", err1.ToString());

        var out2 = new StringWriter();
        var err2 = new StringWriter();
        var code2 = await MigrationCommand.RunAsync([], "Host=postgres;Password=super-secret", out2, err2, Apply);
        Assert.Equal(0, code2);
        Assert.Contains("already up to date", out2.ToString());
        Assert.Equal("", err2.ToString());
    }

    [Fact]
    public async Task MigrateCommandRejectsMissingConnectionAndDoesNotLeakSecretsOnFailure()
    {
        var outMissing = new StringWriter();
        var errMissing = new StringWriter();
        Assert.Equal(2, await MigrationCommand.RunAsync([], null, outMissing, errMissing));
        Assert.Contains("AGENTOS_POSTGRES", errMissing.ToString());

        var outExtra = new StringWriter();
        var errExtra = new StringWriter();
        Assert.Equal(2, await MigrationCommand.RunAsync(["extra"], "Host=postgres", outExtra, errExtra));

        var outFail = new StringWriter();
        var errFail = new StringWriter();
        var failCode = await MigrationCommand.RunAsync(
            [],
            "Host=postgres;Password=super-secret-value",
            outFail,
            errFail,
            (_, _) => throw new InvalidOperationException("Failed with Password=super-secret-value"));
        Assert.Equal(1, failCode);
        Assert.DoesNotContain("super-secret-value", errFail.ToString(), StringComparison.Ordinal);
    }

    private static void AssertMinimalStatus(string body, string expectedStatus)
    {
        using var doc = JsonDocument.Parse(body);
        var properties = doc.RootElement.EnumerateObject().ToList();
        var status = Assert.Single(properties);
        Assert.Equal("status", status.Name);
        Assert.Equal(expectedStatus, status.Value.GetString());
    }

    private static void AssertRevealsNothing(string body)
    {
        Assert.DoesNotContain("secret-tenant", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-user", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-exec-42", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretApp", body, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FailingExecutionStore : IExecutionStore
    {
        public Task<long> GetEpochAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("connection refused (Password=should-never-leak)");

        public Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RunningHealthApi : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }

        private RunningHealthApi(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public static async Task<RunningHealthApi> Start(
            IExecutionStore store, AdmissionPipeline pipeline, ApiAccess access,
            Func<CancellationToken, Task<bool>>? readinessCheck = null)
        {
            var app = ExecutionApi.Create(store, pipeline, access, listenUrl: "http://127.0.0.1:0", readinessCheck: readinessCheck);
            await app.StartAsync();
            return new RunningHealthApi(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
