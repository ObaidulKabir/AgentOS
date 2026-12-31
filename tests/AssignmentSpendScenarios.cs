using System.Net;
using System.Text;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Xunit;

namespace AgentOS.Tests;

/// <summary>
/// Runs of an agent with <c>allow spend &lt;= N USD per assignment</c> (ADR-0067) that needs more than one model call on a work item, with
/// scripted answers. Each store runs all of it.
/// </summary>
public abstract class AssignmentSpendScenarios
{
    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);

    /// <summary>A store over the same data, as a host that has just started opens it.</summary>
    protected abstract IExecutionStore Reopen();

    protected virtual ExecutionId Execution { get; } = new("exec-agent-spend");

    /// <summary>The agent's limit is below, at and above the application's share for one call, and there may be no share at all.</summary>
    [Theory]
    [InlineData("2", "budget { money <= 10 USD }")]
    [InlineData("5", "budget { money <= 10 USD }")]
    [InlineData("9", "budget { money <= 10 USD }")]
    [InlineData("2", "")]
    public async Task ACheapCallLeavesRoomForTheCallAfterItsTool(string limit, string budget)
    {
        var script = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["gather"] = [Search(0.00012m), Answer("Found two sources.", 0.00012m)],
            ["write"] = [Answer("A brief.", 0.00012m)],
        });

        var (result, state) = await Run(Deploy(limit, budget), script);

        Assert.True(result.Completed, result.Failure + " (" + result.Rejection?.Rule + ")");
        Assert.Equal(2, state.ModelCalls.Count(call => call.WorkItemName == "gather"));
    }

    private static Deployment Deploy(string limit, string budget)
    {
        var compiled = Deployment.Compile($$"""
            module demo.spend

            import std.tools.web.Search

            capability Gather(topic: Text) -> Text { effects read.external }
            capability Write(findings: Text) -> Text { effects none }
            agent Researcher {
              role "Search, then answer."
              provides Gather
              uses Search
              autonomy { allow call allow publish allow tools allow spend <= {{limit}} USD per assignment }
            }
            agent Writer { role "Write." provides Write autonomy { allow call allow publish } }

            application App {
              input topic: Text
              {{budget}}
              objective Answer achievement {
                work gather = Gather(topic) by Researcher
                work write = Write(gather.output) by Writer
              }
            }
            """, Tenant, Host, []);
        Assert.True(compiled.Deployment is not null, compiled.Error + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private async Task<(LocalRunResult Result, ExecutionState State)> Run(Deployment deployment, IInferenceGateway gateway)
    {
        var tools = ToolFiles.ParseTools(
            """{"tools":{"Search":{"description":"Searches.","effect":"read.external","method":"GET","baseUrl":"https://tools.example.test/v1","path":"/search"}}}""",
            _ => null, new HttpClient(new SearchEndpoint()));
        var result = await new LocalWorkRunner(new AdmissionPipeline(Reopen(), deployment.Catalog), gateway, tools: tools).RunPlanAsync(
            deployment.Tenant, deployment.Host, Execution, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "EU payments");
        return (result, (await Reopen().FindExecutionAsync(Execution))!);
    }

    private static TurnResponse Search(decimal? costUsd) =>
        new(string.Empty, null, [new ToolCallRequest("search-" + Guid.NewGuid().ToString("N"), "Search", """{"q":"EU payments"}""")], costUsd);

    private static TurnResponse Answer(string text, decimal? costUsd) => new(string.Empty, text, [], costUsd);

    private sealed class SearchEndpoint : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"hits":2}""", Encoding.UTF8, "application/json") });
    }
}
