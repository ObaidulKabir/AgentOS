using System.Net;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Api.Tests;

/// <summary>Liveness and readiness (ADR-0054): answered without a caller, and they reveal nothing.</summary>
public class HealthApiTests
{
    [Theory]
    [InlineData("/health/live", "live")]
    [InlineData("/health/ready", "ready")]
    public async Task HealthAnswersWithoutACallerAndNamesNothing(string path, string expected)
    {
        await using var app = await Start(isReady: null);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ReadinessFollowsTheHostsCheckWhileLivenessStaysUp()
    {
        var ready = false;
        await using var app = await Start(isReady: _ => Task.FromResult(ready));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var down = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Equal("not ready", await down.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);

        ready = true;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task HealthDoesNotLetAnUnknownCallerReachExecutions()
    {
        await using var app = await Start(isReady: null);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        var execution = await client.GetAsync("/v1/executions/exec-1");

        Assert.NotEqual(HttpStatusCode.OK, execution.StatusCode);
    }

    private static async Task<WebApplication> Start(Func<CancellationToken, Task<bool>>? isReady)
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(store, new AdmissionCatalog([new PrincipalId("operator")], []));
        var app = ExecutionApi.Create(store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0", isReady: isReady);
        await app.StartAsync();
        return app;
    }
}
