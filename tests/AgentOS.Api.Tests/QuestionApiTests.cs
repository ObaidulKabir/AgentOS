using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Api.Tests;

/// <summary>
/// Listing and answering questions through the REST API and Explain API (ADR-0056, decisions 13, 14, 15; AOS-W-QUESTION-API).
/// </summary>
public class QuestionApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");

    private const string AskApp = """
        module demo.ask

        capability Decide(topic: Text) -> Text { effects none }

        agent Engineer {
          role "You decide the technical approach, asking a developer when needed."
          provides Decide
          autonomy {
            allow call
            allow publish
            allow ask by role developer
          }
        }

        application DecideWithPerson {
          input topic: Text
          objective Produce achievement {
            work decide = Decide(topic) by Engineer
          }
        }
        """;

    [Fact]
    public async Task RoleHolderListsAndAnswersQuestionResumingStepAndExplainRecordsAnswerer()
    {
        var turns = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["decide"] =
            [
                new TurnResponse("offering-1", null, [new ToolCallRequest("c1", "ask_person", """{"question":"Which database should we use?","choices":["PostgreSQL","SQLite"]}""")]),
                new TurnResponse("offering-1", "We will use PostgreSQL as confirmed by the developer.", []),
            ],
        });
        await using var host = await QuestionHost.StartAsync(turns);

        var start = await host.ClientFor(Acme, "alice").PostAsJsonAsync("/v1/executions", new
        {
            idempotencyKey = "start-ask-1",
            executionId = "exec-ask-1",
            applicationName = "DecideWithPerson",
            correlationId = "corr-1",
            input = "Choose storage",
        }, Json);
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        // Wait until the worker parks on the open question.
        QuestionListResponse? listed = null;
        for (var i = 0; i < 60; i++)
        {
            listed = await host.ClientFor(Acme, "alice").GetFromJsonAsync<QuestionListResponse>("/v1/executions/exec-ask-1/questions", Json);
            if (listed is { Questions.Count: > 0 })
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.NotNull(listed);
        var question = Assert.Single(listed!.Questions);
        Assert.Equal("question-1", question.Id);
        Assert.Equal("decide", question.WorkItemName);
        Assert.Equal("Engineer", question.Asker);
        Assert.Equal("developer", question.Role);
        Assert.Equal("Which database should we use?", question.Text);
        Assert.Equal(["PostgreSQL", "SQLite"], question.Choices);
        Assert.False(question.Answered);

        // AC-1: alice holds 'developer', answers the question, and the step resumes to completion.
        var answerResponse = await host.ClientFor(Acme, "alice").PostAsJsonAsync(
            "/v1/executions/exec-ask-1/questions/question-1/answer",
            new { answer = "Use PostgreSQL", idempotencyKey = "ans-1" },
            Json);
        Assert.Equal(HttpStatusCode.OK, answerResponse.StatusCode);
        var answerBody = await answerResponse.Content.ReadFromJsonAsync<AdmissionResponse>(Json);
        Assert.True(answerBody!.Accepted);

        // Wait for the resumed step to complete the execution.
        ExecutionResponse? finalExecution = null;
        for (var i = 0; i < 60; i++)
        {
            finalExecution = await host.ClientFor(Acme, "alice").GetFromJsonAsync<ExecutionResponse>("/v1/executions/exec-ask-1", Json);
            if (finalExecution?.Phase == "Completed")
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.NotNull(finalExecution);
        Assert.Equal("Completed", finalExecution!.Phase);
        Assert.Contains(turns.Requests.Last().Messages, msg => msg.Content is { } c && c.Contains("Use PostgreSQL", StringComparison.Ordinal));

        // Explain API lists the question and its answerer for the step.
        var explained = await host.ClientFor(Acme, "alice").GetFromJsonAsync<StepExplanation>("/v1/executions/exec-ask-1/explanation?workItem=decide", Json);
        Assert.NotNull(explained);
        var explainedQuestion = Assert.Single(explained!.Questions!);
        Assert.Equal("question-1", explainedQuestion.Id);
        Assert.Equal("Engineer", explainedQuestion.Asker);
        Assert.Equal("developer", explainedQuestion.Role);
        Assert.True(explainedQuestion.Answered);
        Assert.Equal("alice", explainedQuestion.Answerer);
        Assert.Contains(explained.Commands, cmd => cmd.Command == CommandTypes.AskQuestion && cmd.Admitted);
        Assert.Contains(explained.Commands, cmd => cmd.Command == CommandTypes.AnswerQuestion && cmd.Admitted);
    }

    [Fact]
    public async Task CallerWithoutRoleSeesNothingGetsIdentical404AsMissingQuestionAndSecondAnswerIsRefused()
    {
        var turns = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["decide"] =
            [
                new TurnResponse("offering-1", null, [new ToolCallRequest("c1", "ask_person", """{"question":"Secret deployment question?","choices":["A","B"]}""")]),
                new TurnResponse("offering-1", "Done.", []),
            ],
        });
        await using var host = await QuestionHost.StartAsync(turns);

        var start = await host.ClientFor(Acme, "alice").PostAsJsonAsync("/v1/executions", new
        {
            idempotencyKey = "start-ask-2",
            executionId = "exec-ask-2",
            applicationName = "DecideWithPerson",
            correlationId = "corr-2",
            input = "Deploy",
        }, Json);
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        // Wait for question-1 to be recorded.
        for (var i = 0; i < 60; i++)
        {
            var check = await host.ClientFor(Acme, "alice").GetFromJsonAsync<QuestionListResponse>("/v1/executions/exec-ask-2/questions", Json);
            if (check is { Questions.Count: > 0 })
            {
                break;
            }

            await Task.Delay(25);
        }

        // AC-5: bob has ReadExecution + Answer grants, but does NOT hold the 'developer' role.
        var bobList = await host.ClientFor(Acme, "bob").GetFromJsonAsync<QuestionListResponse>("/v1/executions/exec-ask-2/questions", Json);
        Assert.NotNull(bobList);
        Assert.Empty(bobList!.Questions);

        // AC-5: bob answering question-1 gets the exact same 404 status and body as answering a question that does not exist.
        var bobExisting = await host.ClientFor(Acme, "bob").PostAsJsonAsync(
            "/v1/executions/exec-ask-2/questions/question-1/answer",
            new { answer = "Trying to answer", idempotencyKey = "bob-try-1" },
            Json);
        var bobMissing = await host.ClientFor(Acme, "bob").PostAsJsonAsync(
            "/v1/executions/exec-ask-2/questions/question-999/answer",
            new { answer = "Trying to answer", idempotencyKey = "bob-try-2" },
            Json);
        Assert.Equal(HttpStatusCode.NotFound, bobExisting.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, bobMissing.StatusCode);
        Assert.Equal(await bobMissing.Content.ReadAsStringAsync(), await bobExisting.Content.ReadAsStringAsync());

        // Another tenant gets 404 on both list and answer.
        var otherList = await host.ClientFor(Other, "outsider").GetAsync("/v1/executions/exec-ask-2/questions");
        var otherAnswer = await host.ClientFor(Other, "outsider").PostAsJsonAsync(
            "/v1/executions/exec-ask-2/questions/question-1/answer",
            new { answer = "Nope" },
            Json);
        Assert.Equal(HttpStatusCode.NotFound, otherList.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherAnswer.StatusCode);

        // Alice answers first (succeeds), then a second answer is refused with 409 Conflict.
        var first = await host.ClientFor(Acme, "alice").PostAsJsonAsync(
            "/v1/executions/exec-ask-2/questions/question-1/answer",
            new { answer = "A", idempotencyKey = "alice-first" },
            Json);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await host.ClientFor(Acme, "alice").PostAsJsonAsync(
            "/v1/executions/exec-ask-2/questions/question-1/answer",
            new { answer = "B", idempotencyKey = "alice-second" },
            Json);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    private sealed class QuestionHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _url;

        private QuestionHost(WebApplication app)
        {
            _app = app;
            _url = new Uri(app.Urls.Single());
        }

        public static async Task<QuestionHost> StartAsync(IInferenceGateway gateway)
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            var alice = new PrincipalId("alice");
            var bob = new PrincipalId("bob");
            var outsider = new PrincipalId("outsider");
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"]), new AccessTenant(Other, ["local"])],
                [
                    new AccessPrincipal(Acme, alice, PrincipalKind.Human),
                    new AccessPrincipal(Acme, bob, PrincipalKind.Human),
                    new AccessPrincipal(Other, outsider, PrincipalKind.Human),
                ],
                [
                    new Grant(Acme, alice, AdmissionActions.StartExecution),
                    new Grant(Acme, alice, AdmissionActions.ReadExecution),
                    new Grant(Acme, alice, AdmissionActions.Answer),
                    new Grant(Acme, bob, AdmissionActions.ReadExecution),
                    new Grant(Acme, bob, AdmissionActions.Answer),
                    new Grant(Other, outsider, AdmissionActions.ReadExecution),
                    new Grant(Other, outsider, AdmissionActions.Answer),
                ],
                [
                    new RoleBinding(Acme, "DecideWithPerson", "developer", [alice], []),
                ]), DateTimeOffset.UtcNow);

            var hostPrincipal = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
            var compilation = Deployment.Compile(AskApp, Acme, hostPrincipal, [alice, bob]);
            Assert.NotNull(compilation.Deployment);
            var deployment = compilation.Deployment!;
            var catalog = deployment.Catalog.WithAccess(registry);
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, catalog);
            var hosted = new HostedApplication(deployment, gateway, "offering-1");
            var app = ExecutionApi.Create(
                store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
                application: hosted, holdsRole: registry.HoldsRole);
            await app.StartAsync();
            return new QuestionHost(app);
        }

        public HttpClient ClientFor(TenantId tenant, string principal)
        {
            var client = new HttpClient { BaseAddress = _url };
            client.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, tenant.Value);
            client.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, principal);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
