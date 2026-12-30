using System.Text.Json;
using AgentOS.Client;

namespace AgentOS.Cli;

/// <summary>
/// <c>aos follow &lt;execution&gt; [--output]</c> (ADR-0057, decision 7): follows an execution's event stream through
/// <see cref="AgentOsClient"/>, and with <c>--output</c> opts in to <c>?output=true</c> and prints model output parts as they arrive.
/// </summary>
public static class FollowCommand
{
    public const string DefaultApiUrl = "http://localhost:5000";

    public static async Task<int> RunAsync(
        string[] args, TextWriter stdout, TextWriter stderr, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        var apiUrl = Environment.GetEnvironmentVariable("AGENTOS_API_URL") ?? DefaultApiUrl;
        var token = Environment.GetEnvironmentVariable("AGENTOS_TOKEN");
        var tenant = Environment.GetEnvironmentVariable("AGENTOS_TENANT");
        var principal = Environment.GetEnvironmentVariable("AGENTOS_PRINCIPAL");
        var showOutput = false;
        long after = 0;
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--output":
                    showOutput = true;
                    break;
                case "--after":
                    if (i + 1 >= args.Length || !long.TryParse(args[++i], out after) || after < 0)
                    {
                        stderr.WriteLine("aos: --after needs a non-negative sequence number");
                        return 2;
                    }

                    break;
                case "--api":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --api needs a URL"); return 2; }
                    apiUrl = args[++i];
                    break;
                case "--token":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --token needs a bearer token"); return 2; }
                    token = args[++i];
                    break;
                case "--tenant":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --tenant needs a tenant id"); return 2; }
                    tenant = args[++i];
                    break;
                case "--principal":
                    if (i + 1 >= args.Length) { stderr.WriteLine("aos: --principal needs a principal id"); return 2; }
                    principal = args[++i];
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count != 1)
        {
            stderr.WriteLine("aos: usage: aos follow <execution> [--output] [--after <seq>] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]");
            return 2;
        }

        var executionId = positional[0];
        using var ownedHttp = httpClient is null ? CreateHttpClient(apiUrl, token, tenant, principal) : null;
        var http = httpClient ?? ownedHttp!;
        if (httpClient is not null && string.IsNullOrWhiteSpace(token))
        {
            if (!string.IsNullOrWhiteSpace(tenant) && !http.DefaultRequestHeaders.Contains("X-AgentOS-Tenant"))
                http.DefaultRequestHeaders.Add("X-AgentOS-Tenant", tenant);
            if (!string.IsNullOrWhiteSpace(principal) && !http.DefaultRequestHeaders.Contains("X-AgentOS-Principal"))
                http.DefaultRequestHeaders.Add("X-AgentOS-Principal", principal);
        }

        ITokenProvider? tokenProvider = string.IsNullOrWhiteSpace(token) ? null : new StaticTokenProvider(token);
        var client = new AgentOsClient(http, tokenProvider);
        var wrotePart = false;
        OutputHandlers? handlers = showOutput
            ? new OutputHandlers(
                OnPart: (part, _) =>
                {
                    stdout.Write(part.Text);
                    stdout.Flush();
                    wrotePart = true;
                    return ValueTask.CompletedTask;
                },
                OnReset: (reset, _) =>
                {
                    if (wrotePart)
                    {
                        stdout.WriteLine();
                        wrotePart = false;
                    }

                    stdout.WriteLine($"[output reset: {reset.WorkItemName} attempt {reset.Attempt}]");
                    stdout.Flush();
                    return ValueTask.CompletedTask;
                })
            : null;

        try
        {
            await foreach (var ev in client.FollowAsync(executionId, after, cancellationToken, handlers).ConfigureAwait(false))
            {
                if (wrotePart)
                {
                    stdout.WriteLine();
                    wrotePart = false;
                }

                stdout.WriteLine($"#{ev.Sequence} {ev.Type}");
                // A server from before outcomes were recorded names no acceptance.
                if (ev.EndsExecution && ev.Payload.ValueKind == JsonValueKind.Object
                    && ev.Payload.TryGetProperty("acceptance", out var acceptance) && acceptance.ValueKind == JsonValueKind.String)
                {
                    stdout.WriteLine($"acceptance {acceptance.GetString()}");
                }

                stdout.Flush();
            }

            return 0;
        }
        catch (Exception ex) when (ex is AgentOsApiException or AgentOsConnectionException or HttpRequestException or ArgumentException)
        {
            stderr.WriteLine($"aos: {ex.Message}");
            return 1;
        }
    }

    private static HttpClient CreateHttpClient(string apiUrl, string? token, string? tenant, string? principal)
    {
        var http = new HttpClient { BaseAddress = new Uri(apiUrl) };
        if (string.IsNullOrWhiteSpace(token))
        {
            http.DefaultRequestHeaders.Add("X-AgentOS-Tenant", string.IsNullOrWhiteSpace(tenant) ? "local" : tenant);
            http.DefaultRequestHeaders.Add("X-AgentOS-Principal", string.IsNullOrWhiteSpace(principal) ? "aos-api" : principal);
        }

        return http;
    }

    private sealed class StaticTokenProvider(string token) : ITokenProvider
    {
        public ValueTask<string> GetTokenAsync(string? rejectedToken = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(token);
    }
}
