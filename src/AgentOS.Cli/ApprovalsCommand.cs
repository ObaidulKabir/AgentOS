using System.Text.Json;
using AgentOS.Client;

namespace AgentOS.Cli;

/// <summary>
/// <c>aos approvals &lt;execution&gt;</c>, <c>aos approve &lt;execution&gt; &lt;approval-id&gt; [reason]</c> and
/// <c>aos refuse &lt;execution&gt; &lt;approval-id&gt; [reason]</c> (ADR-0056, decision 13). Talks to the AgentOS REST API
/// through <see cref="AgentOsClient"/>, with the same connection options as <c>aos questions</c>.
/// </summary>
public static class ApprovalsCommand
{
    private const string ListUsage =
        "aos: usage: aos approvals <execution> [--state pending|decided|all] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]";

    public static async Task<int> RunListAsync(
        string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        if (!QuestionsCommand.TryParseCommon(args, stderr, out var opts, out var positional, allowState: true, stateValues: "pending, decided, all"))
        {
            return 2;
        }

        if (positional.Count != 1)
        {
            stderr.WriteLine(ListUsage);
            return 2;
        }

        var executionId = positional[0];
        using var ownedHttp = httpClient is null ? QuestionsCommand.CreateHttpClient(opts) : null;
        var client = QuestionsCommand.CreateClient(httpClient ?? ownedHttp!, opts);
        try
        {
            var list = await client.ListApprovalsAsync(executionId, opts.State, cancellationToken).ConfigureAwait(false);
            if (list.Approvals.Count == 0)
            {
                stdout.WriteLine(string.IsNullOrWhiteSpace(opts.State) || opts.State == "pending" ? "No pending approvals." : "No approvals.");
                return 0;
            }

            foreach (var approval in list.Approvals)
            {
                var step = string.IsNullOrWhiteSpace(approval.WorkItemName) ? "" : approval.WorkItemName + ", ";
                var status = approval.Status switch
                {
                    "pending" when approval.Deadline is { } deadline => $"pending until {deadline.UtcDateTime:yyyy-MM-dd HH:mm} UTC",
                    "approved" or "refused" when approval.Decider is { } decider => $"{approval.Status} by {decider}",
                    _ => approval.Status,
                };
                stdout.WriteLine(
                    $"{approval.Id} [{step}role={approval.Role}, from={approval.Requester}, {status}]: {approval.CommandType} on {approval.Target} ({approval.Stage}: {approval.Rule})");
                stdout.WriteLine($"  arguments: {JsonSerializer.Serialize(approval.Arguments)}");
                if (!string.IsNullOrWhiteSpace(approval.Reason))
                {
                    stdout.WriteLine($"  reason: {approval.Reason}");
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

    public static Task<int> RunApproveAsync(
        string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient = null, CancellationToken cancellationToken = default) =>
        RunDecideAsync("approve", approved: true, args, stdout, stderr, httpClient, cancellationToken);

    public static Task<int> RunRefuseAsync(
        string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient = null, CancellationToken cancellationToken = default) =>
        RunDecideAsync("refuse", approved: false, args, stdout, stderr, httpClient, cancellationToken);

    private static async Task<int> RunDecideAsync(
        string verb, bool approved, string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient, CancellationToken cancellationToken)
    {
        if (!QuestionsCommand.TryParseCommon(args, stderr, out var opts, out var positional, allowState: false))
        {
            return 2;
        }

        if (positional.Count < 2)
        {
            stderr.WriteLine($"aos: usage: aos {verb} <execution> <approval-id> [reason] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]");
            return 2;
        }

        var executionId = positional[0];
        var approvalId = positional[1];
        var reason = positional.Count > 2 ? string.Join(" ", positional.Skip(2)) : null;
        using var ownedHttp = httpClient is null ? QuestionsCommand.CreateHttpClient(opts) : null;
        var client = QuestionsCommand.CreateClient(httpClient ?? ownedHttp!, opts);
        try
        {
            var result = await client.DecideApprovalAsync(executionId, approvalId, approved, reason, cancellationToken: cancellationToken).ConfigureAwait(false);
            stdout.WriteLine($"{(approved ? "Approved" : "Refused")} {approvalId} on {result.Execution.Id} (revision {result.Execution.Revision}).");
            return 0;
        }
        catch (Exception ex) when (ex is AgentOsApiException or HttpRequestException or ArgumentException)
        {
            stderr.WriteLine($"aos: {ex.Message}");
            return 1;
        }
    }
}
