using System.Text.Json;

namespace AgentOS.Gateways.Agents;

/// <summary>An agents file that cannot be used (ADR-0055, point 2). The message names the entry and the reason.</summary>
public sealed class ExternalAgentsFileException(string message) : Exception(message);

/// <summary>
/// One external agent the operator names (ADR-0055, point 2): its name, the address of its Agent Card, the one skill it may be
/// used for, the price reserved for each task in USD, and the name of the environment variable that holds its key. The file
/// never holds the key itself.
/// </summary>
/// <param name="RecognisesDuplicates">
/// The operator says this agent treats a resent message with the same message id as the same request, so a message whose reply
/// was lost may be sent again. Otherwise it never is, and the delegation is held for a person (ADR-0055 point 4).
/// </param>
/// <param name="PollSeconds">How often the host asks the agent how its task is going.</param>
/// <param name="TimeLimitMinutes">How long a task may run before the host cancels it and the delegation fails.</param>
public sealed record ExternalAgentEntry(
    string Name, Uri CardUrl, string Skill, decimal PricePerTaskUsd, string? KeyVariable, bool RecognisesDuplicates = false,
    int PollSeconds = ExternalAgentEntry.DefaultPollSeconds, int TimeLimitMinutes = ExternalAgentEntry.DefaultTimeLimitMinutes,
    bool Sandboxed = false)
{
    public const int DefaultPollSeconds = 15;
    public const int DefaultTimeLimitMinutes = 60;
}

/// <summary>
/// Reads an agents file: <c>{"agents": [{"name", "card", "skill", "pricePerTaskUsd", "keyVariable", "recognisesDuplicates", "pollSeconds", "timeLimitMinutes"}]}</c>. Every external
/// agent AgentOS may reach is named here; none is discovered at run time.
/// </summary>
public static class ExternalAgentsFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowTrailingCommas = false };

    public static IReadOnlyList<ExternalAgentEntry> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        FileShape? file;
        try
        {
            file = JsonSerializer.Deserialize<FileShape>(json, Json);
        }
        catch (JsonException ex)
        {
            throw new ExternalAgentsFileException($"it is not valid JSON: {ex.Message}");
        }

        if (file?.Agents is not { Count: > 0 } agents)
        {
            throw new ExternalAgentsFileException("it names no agents under \"agents\"");
        }

        var entries = new List<ExternalAgentEntry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            var at = $"agents[{i}]";
            if (string.IsNullOrWhiteSpace(agent.Name))
                throw new ExternalAgentsFileException($"{at} has no \"name\"");
            if (!names.Add(agent.Name))
                throw new ExternalAgentsFileException($"{at} repeats the name '{agent.Name}'");
            if (!Uri.TryCreate(agent.Card, UriKind.Absolute, out var card) || !IsAllowedAddress(card))
                throw new ExternalAgentsFileException($"agent '{agent.Name}': \"card\" must be an https address, or http on this machine only");
            if (string.IsNullOrWhiteSpace(agent.Skill))
                throw new ExternalAgentsFileException($"agent '{agent.Name}' has no \"skill\"");
            if (agent.PricePerTaskUsd is not { } price || price <= 0m)
                throw new ExternalAgentsFileException($"agent '{agent.Name}': \"pricePerTaskUsd\" must be a price above 0");
            if (agent.KeyVariable is { } variable && (variable.Length == 0 || variable.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))))
                throw new ExternalAgentsFileException($"agent '{agent.Name}': \"keyVariable\" names an environment variable, of letters, digits and '_'");

            if (agent.PollSeconds is { } poll && poll is < 1 or > 3600)
                throw new ExternalAgentsFileException($"agent '{agent.Name}': \"pollSeconds\" must be from 1 to 3600");
            if (agent.TimeLimitMinutes is { } limit && limit is < 1 or > 10080)
                throw new ExternalAgentsFileException($"agent '{agent.Name}': \"timeLimitMinutes\" must be from 1 to 10080 (a week)");

            entries.Add(new ExternalAgentEntry(
                agent.Name, card, agent.Skill, price, agent.KeyVariable, agent.RecognisesDuplicates ?? false,
                agent.PollSeconds ?? ExternalAgentEntry.DefaultPollSeconds, agent.TimeLimitMinutes ?? ExternalAgentEntry.DefaultTimeLimitMinutes,
                agent.Sandboxed ?? false));
        }

        return entries;
    }

    /// <summary>Only https is called, or http on this machine (ADR-0055, point 2).</summary>
    public static bool IsAllowedAddress(Uri address) =>
        address.IsAbsoluteUri && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback));

    private sealed record FileShape(List<AgentShape>? Agents);

    private sealed record AgentShape(string? Name, string? Card, string? Skill, decimal? PricePerTaskUsd, string? KeyVariable, bool? RecognisesDuplicates, int? PollSeconds, int? TimeLimitMinutes, bool? Sandboxed);
}
