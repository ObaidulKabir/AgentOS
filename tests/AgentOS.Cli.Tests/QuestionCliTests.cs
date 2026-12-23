using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentOS.Cli.Tests;

/// <summary>
/// CLI <c>aos questions</c> and <c>aos answer</c> commands (ADR-0056, AOS-W-QUESTION-API).
/// </summary>
public class QuestionCliTests
{
    [Fact]
    public async Task QuestionsCommandListsVisibleOpenQuestionsWithChoices()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, """
            {"executionId":"exec-1","revision":4,"questions":[
              {"id":"question-1","workItemName":"decide","asker":"Engineer","text":"Which database?","choices":["PostgreSQL","SQLite"],"role":"developer","answered":false}
            ]}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await QuestionsCommand.RunListAsync(["exec-1", "--tenant", "acme", "--principal", "alice"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("/v1/executions/exec-1/questions", handler.LastUri?.PathAndQuery);
        Assert.Contains("question-1 [decide, role=developer, from=Engineer, open]: Which database?", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("choices: PostgreSQL | SQLite", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuestionsCommandPrintsMessageWhenNoQuestionsAreVisible()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, """{"executionId":"exec-1","revision":4,"questions":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await QuestionsCommand.RunListAsync(["exec-1"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Contains("No open questions.", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnswerCommandSubmitsAnswerTextAndReportsUpdatedRevision()
    {
        var handler = new FakeApiHandler(HttpStatusCode.OK, """
            {"accepted":true,"duplicate":false,"decidingStage":"Apply","rule":"applied","rejectionCode":null,"message":"ok",
             "execution":{"id":"exec-1","tenant":"acme","applicationName":"DecideWithPerson","phase":"Running","revision":5,"input":"x"},
             "trace":[]}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await QuestionsCommand.RunAnswerAsync(["exec-1", "question-1", "Use", "PostgreSQL"], stdout, stderr, http);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("/v1/executions/exec-1/questions/question-1/answer", handler.LastUri?.PathAndQuery);
        Assert.Equal("Use PostgreSQL", (string?)JsonNode.Parse(handler.LastBody!)!["answer"]);
        Assert.Contains("Answered question-1 on exec-1 (revision 5).", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnswerCommandReturnsExitCode1WhenRefusedByApi()
    {
        var handler = new FakeApiHandler(HttpStatusCode.NotFound, """{"message":"There is no question with this id that the issuer may answer."}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await QuestionsCommand.RunAnswerAsync(["exec-1", "question-1", "Nope"], stdout, stderr, http);

        Assert.Equal(1, exit);
        Assert.Contains("no question with this id", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingArgumentsReturnExitCode2WithUsage()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        Assert.Equal(2, await Cli.RunAsync(["questions"], stdout, stderr));
        Assert.Contains("aos: usage: aos questions <execution>", stderr.ToString(), StringComparison.Ordinal);
        stderr.GetStringBuilder().Clear();

        Assert.Equal(2, await Cli.RunAsync(["answer", "exec-1", "question-1"], stdout, stderr));
        Assert.Contains("aos: usage: aos answer <execution>", stderr.ToString(), StringComparison.Ordinal);
    }

    private sealed class FakeApiHandler(HttpStatusCode status, string responseJson) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }
}
