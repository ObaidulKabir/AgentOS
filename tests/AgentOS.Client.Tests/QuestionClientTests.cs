using System.Net;
using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;
using Microsoft.AspNetCore.Builder;

namespace AgentOS.Client.Tests;

/// <summary>
/// SDK <see cref="AgentOsClient.ListQuestionsAsync"/> and <see cref="AgentOsClient.AnswerQuestionAsync"/> against a live
/// API host (ADR-0056, AOS-W-QUESTION-API).
/// </summary>
public class QuestionClientTests
{
    private static readonly TenantId Acme = new("acme");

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
    public async Task ClientListsAndAnswersOpenQuestionAndEnforcesRoleVisibility()
    {
        var turns = new ScriptedTurnGateway(new Dictionary<string, IEnumerable<TurnResponse>>
        {
            ["decide"] =
            [
                new TurnResponse("offering-1", null, [new ToolCallRequest("c1", "ask_person", """{"question":"Target framework?","choices":["net10.0","net9.0"]}""")]),
                new TurnResponse("offering-1", "Targeting net10.0.", []),
            ],
        });
        await using var host = await Host.StartAsync(turns);

        var alice = host.ClientFor("alice");
        var bob = host.ClientFor("bob");

        await alice.StartAsync(new StartRequest("DecideWithPerson", "Choose TFM", executionId: "exec-sdk-q1"));

        QuestionList? list = null;
        for (var i = 0; i < 60; i++)
        {
            list = await alice.ListQuestionsAsync("exec-sdk-q1");
            if (list.Questions.Count > 0)
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.NotNull(list);
        var q = Assert.Single(list!.Questions);
        Assert.Equal("question-1", q.Id);
        Assert.Equal("Target framework?", q.Text);
        Assert.Equal(["net10.0", "net9.0"], q.Choices);

        // Bob has no 'developer' role -> sees no questions and gets 404 when trying to answer.
        var bobList = await bob.ListQuestionsAsync("exec-sdk-q1");
        Assert.Empty(bobList.Questions);
        var bobError = await Assert.ThrowsAsync<NotFoundException>(() => bob.AnswerQuestionAsync("exec-sdk-q1", "question-1", "net9.0"));
        Assert.Equal(HttpStatusCode.NotFound, bobError.Status);

        // Alice answers -> admitted and execution completes.
        var answered = await alice.AnswerQuestionAsync("exec-sdk-q1", "question-1", "net10.0", idempotencyKey: "sdk-ans-1");
        Assert.False(answered.Duplicate);
        Assert.Equal("applied", answered.Rule);

        // Second answer with a new key is refused with 409 Conflict.
        var secondError = await Assert.ThrowsAsync<CommandRejectedException>(() =>
            alice.AnswerQuestionAsync("exec-sdk-q1", "question-1", "net9.0", idempotencyKey: "sdk-ans-2"));
        Assert.Equal(HttpStatusCode.Conflict, secondError.Status);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _url;
        private readonly List<HttpClient> _clients = [];

        private Host(WebApplication app)
        {
            _app = app;
            _url = new Uri(app.Urls.Single());
        }

        public static async Task<Host> StartAsync(IInferenceGateway gateway)
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            var alice = new PrincipalId("alice");
            var bob = new PrincipalId("bob");
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"])],
                [
                    new AccessPrincipal(Acme, alice, PrincipalKind.Human),
                    new AccessPrincipal(Acme, bob, PrincipalKind.Human),
                ],
                [
                    new Grant(Acme, alice, AdmissionActions.StartExecution),
                    new Grant(Acme, alice, AdmissionActions.ReadExecution),
                    new Grant(Acme, alice, AdmissionActions.Answer),
                    new Grant(Acme, bob, AdmissionActions.ReadExecution),
                    new Grant(Acme, bob, AdmissionActions.Answer),
                ],
                [
                    new RoleBinding(Acme, "DecideWithPerson", "developer", [alice], []),
                ]), DateTimeOffset.UtcNow);

            var hostPrincipal = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
            var compilation = Deployment.Compile(AskApp, Acme, hostPrincipal, [alice, bob]);
            var deployment = compilation.Deployment!;
            var catalog = deployment.Catalog.WithAccess(registry);
            var store = new InMemoryExecutionStore();
            var pipeline = new AdmissionPipeline(store, catalog);
            var app = ExecutionApi.Create(
                store, pipeline, ApiAccess.LocalHeaders(), listenUrl: "http://127.0.0.1:0",
                application: new HostedApplication(deployment, gateway, "offering-1"), holdsRole: registry.HoldsRole);
            await app.StartAsync();
            return new Host(app);
        }

        public AgentOsClient ClientFor(string principal)
        {
            var http = new HttpClient { BaseAddress = _url };
            http.DefaultRequestHeaders.Add(ExecutionApi.TenantHeader, Acme.Value);
            http.DefaultRequestHeaders.Add(ExecutionApi.PrincipalHeader, principal);
            _clients.Add(http);
            return new AgentOsClient(http, tokens: null);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients)
                client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
