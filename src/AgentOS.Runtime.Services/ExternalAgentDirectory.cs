using AgentOS.Gateways.Agents;
using AgentOS.Kernel.Admission;

namespace AgentOS.Runtime.Services;

/// <summary>
/// The external agents a deployment may hand work to (ADR-0055, point 1): each one the agents file names, with the card the host
/// read when the deployment started. A card that cannot be read, or that does not offer the declared skill, stops the deployment.
/// </summary>
public sealed class ExternalAgentDirectory
{
    private readonly Dictionary<string, ExternalAgent> _agents;

    private ExternalAgentDirectory(IEnumerable<ExternalAgent> agents) =>
        _agents = agents.ToDictionary(agent => agent.Settings.Name, StringComparer.Ordinal);

    /// <summary>One declared agent: what the agents file says, and its card as read at deployment.</summary>
    public sealed record ExternalAgent(ExternalAgentEntry Settings, AgentCard Card);

    /// <summary>The agents as admission knows them: name, skill, price and card hash.</summary>
    public IReadOnlyList<DeclaredExternalAgent> Declared =>
        _agents.Values.Select(agent => new DeclaredExternalAgent(agent.Settings.Name, agent.Settings.Skill, agent.Settings.PricePerTaskUsd, agent.Card.Hash)).ToArray();

    public ExternalAgent? Find(string name) => _agents.GetValueOrDefault(name);

    /// <summary>Reads the agents file's text and every card it names.</summary>
    /// <exception cref="ExternalAgentsFileException">The file is wrong, or an agent's card is unreadable or lacks its skill; the message names the agent.</exception>
    public static async Task<ExternalAgentDirectory> LoadAsync(string json, IAgentGateway gateway, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var agents = new List<ExternalAgent>();
        foreach (var entry in ExternalAgentsFile.Parse(json))
        {
            AgentCard card;
            try
            {
                card = await gateway.ReadCardAsync(entry.CardUrl, cancellationToken).ConfigureAwait(false);
            }
            catch (AgentGatewayException ex)
            {
                throw new ExternalAgentsFileException($"agent '{entry.Name}': its card could not be read: {ex.Message}");
            }

            if (!card.SkillIds.Contains(entry.Skill, StringComparer.Ordinal))
            {
                throw new ExternalAgentsFileException(
                    $"agent '{entry.Name}': its card offers no skill '{entry.Skill}' (it offers {(card.SkillIds.Count == 0 ? "none" : string.Join(", ", card.SkillIds))})");
            }

            agents.Add(new ExternalAgent(entry, card));
        }

        return new ExternalAgentDirectory(agents);
    }
}
