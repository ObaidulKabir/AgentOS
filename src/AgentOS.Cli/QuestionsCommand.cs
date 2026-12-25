using AgentOS.Client;

namespace AgentOS.Cli;

/// <summary>
/// <c>aos questions &lt;execution&gt;</c> and <c>aos answer &lt;execution&gt; &lt;question-id&gt; &lt;text&gt;</c> (ADR-0056, decision 13).
/// Talks to the AgentOS REST API through <see cref="AgentOsClient"/>; no special protocol or direct store access.
/// </summary>
public static class QuestionsCommand
{
    public const string DefaultApiUrl = "http://localhost:5000";

    public static async Task<int> RunListAsync(
        string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        if (!TryParseCommon(args, stderr, out var opts, out var positional, allowState: true))
        {
            return 2;
        }

        if (positional.Count != 1)
        {
            stderr.WriteLine("aos: usage: aos questions <execution> [--state open|answered|all] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]");
            return 2;
        }

        var executionId = positional[0];
        using var ownedHttp = httpClient is null ? CreateHttpClient(opts) : null;
        var client = CreateClient(httpClient ?? ownedHttp!, opts);
        try
        {
            var list = await client.ListQuestionsAsync(executionId, opts.State, cancellationToken).ConfigureAwait(false);
            if (list.Questions.Count == 0)
            {
                stdout.WriteLine("No open questions.");
                return 0;
            }

            foreach (var question in list.Questions)
            {
                var status = question.Answered ? $"answered by {question.Answerer}" : "open";
                stdout.WriteLine($"{question.Id} [{question.WorkItemName}, role={question.Role}, from={question.Asker}, {status}]: {question.Text}");
                if (question.Choices.Count > 0)
                {
                    stdout.WriteLine($"  choices: {string.Join(" | ", question.Choices)}");
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is AgentOsApiException or HttpRequestException or ArgumentException)
        {
            stderr.WriteLine($"aos: {ex.Message}");
            return 1;
        }
    }

    public static async Task<int> RunAnswerAsync(
        string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        if (!TryParseCommon(args, stderr, out var opts, out var positional, allowState: false))
        {
            return 2;
        }

        if (positional.Count < 3)
        {
            stderr.WriteLine("aos: usage: aos answer <execution> <question-id> <text> [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]");
            return 2;
        }

        var executionId = positional[0];
        var questionId = positional[1];
        var answerText = string.Join(" ", positional.Skip(2));
        using var ownedHttp = httpClient is null ? CreateHttpClient(opts) : null;
        var client = CreateClient(httpClient ?? ownedHttp!, opts);
        try
        {
            var result = await client.AnswerQuestionAsync(executionId, questionId, answerText, cancellationToken: cancellationToken).ConfigureAwait(false);
            stdout.WriteLine($"Answered {questionId} on {result.Execution.Id} (revision {result.Execution.Revision}).");
            return 0;
        }
        catch (Exception ex) when (ex is AgentOsApiException or HttpRequestException or ArgumentException)
        {
            stderr.WriteLine($"aos: {ex.Message}");
            return 1;
        }
    }

    internal sealed record ConnectionOptions(string ApiUrl, string? Token, string? Tenant, string? Principal, string? State);

    internal static bool TryParseCommon(
        string[] args, TextWriter stderr, out ConnectionOptions options, out List<string> positional, bool allowState,
        string stateValues = "open, answered, all")
    {
        var apiUrl = Environment.GetEnvironmentVariable("AGENTOS_API_URL") ?? DefaultApiUrl;
        var token = Environment.GetEnvironmentVariable("AGENTOS_TOKEN");
        var tenant = Environment.GetEnvironmentVariable("AGENTOS_TENANT");
        var principal = Environment.GetEnvironmentVariable("AGENTOS_PRINCIPAL");
        string? state = null;
        positional = [];
        options = new(apiUrl, token, tenant, principal, state);

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--api":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --api needs a URL"); return false; }
                    apiUrl = args[++i];
                    break;
                case "--token":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --token needs a bearer token"); return false; }
                    token = args[++i];
                    break;
                case "--tenant":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --tenant needs a tenant id"); return false; }
                    tenant = args[++i];
                    break;
                case "--principal":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --principal needs a principal id"); return false; }
                    principal = args[++i];
                    break;
                case "--state" when allowState:
                    if (i + 1 >= args.Length) { stderr.WriteLine($"aos: --state needs a value ({stateValues})"); return false; }
                    state = args[++i];
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        options = new(apiUrl, token, tenant, principal, state);
        return true;
    }

    internal static HttpClient CreateHttpClient(ConnectionOptions opts)
    {
        var http = new HttpClient { BaseAddress = new Uri(opts.ApiUrl) };
        if (string.IsNullOrWhiteSpace(opts.Token))
        {
            http.DefaultRequestHeaders.Add("X-AgentOS-Tenant", string.IsNullOrWhiteSpace(opts.Tenant) ? "local" : opts.Tenant);
            http.DefaultRequestHeaders.Add("X-AgentOS-Principal", string.IsNullOrWhiteSpace(opts.Principal) ? "aos-api" : opts.Principal);
        }

        return http;
    }

    internal static AgentOsClient CreateClient(HttpClient http, ConnectionOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.Token))
        {
            if (!string.IsNullOrWhiteSpace(opts.Tenant) && !http.DefaultRequestHeaders.Contains("X-AgentOS-Tenant"))
                http.DefaultRequestHeaders.Add("X-AgentOS-Tenant", opts.Tenant);
            if (!string.IsNullOrWhiteSpace(opts.Principal) && !http.DefaultRequestHeaders.Contains("X-AgentOS-Principal"))
                http.DefaultRequestHeaders.Add("X-AgentOS-Principal", opts.Principal);
        }

        ITokenProvider? tokenProvider = string.IsNullOrWhiteSpace(opts.Token) ? null : new StaticTokenProvider(opts.Token);
        return new AgentOsClient(http, tokenProvider);
    }

    private sealed class StaticTokenProvider(string token) : ITokenProvider
    {
        public ValueTask<string> GetTokenAsync(string? rejectedToken = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(token);
    }
}
