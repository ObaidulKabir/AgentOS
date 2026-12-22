namespace AgentOS.Gateways.Agents;

/// <summary>
/// An external agent's card as it was read (ADR-0055, point 3): the SHA-256 of its bytes, the endpoint to call, and the ids of
/// the skills it declares.
/// </summary>
public sealed record AgentCard(Uri CardUrl, string Hash, Uri Endpoint, IReadOnlyList<string> SkillIds);

/// <summary>
/// What AgentOS sends to an external agent for one delegated work item (ADR-0055, point 5): the work item's goal and its declared
/// inputs, nothing else. <see cref="MessageId"/> is fixed per delegation, so a resend would carry the same one.
/// </summary>
public sealed record AgentMessage(string MessageId, string Goal, IReadOnlyList<DeclaredInput> Inputs);

/// <summary>One declared input of a delegated work item, by name.</summary>
public sealed record DeclaredInput(string Name, string Value);

/// <summary>The external agent's first answer: the task it started and its state, or a direct reply with no task.</summary>
public sealed record AgentSendResult(string? TaskId, string? State, string? ReplyText);

/// <summary>An external agent could not be reached or answered with an error. The message never holds a key.</summary>
public sealed class AgentGatewayException(string message) : Exception(message);

/// <summary>
/// Reaches agents outside AgentOS (ADR-0055, point 4). Admission and the runtime depend on this port, so another agent protocol is
/// a new implementation, not a change to them. An A2A call made anywhere else is a review finding.
/// </summary>
public interface IAgentGateway
{
    Task<AgentCard> ReadCardAsync(Uri cardUrl, CancellationToken cancellationToken = default);

    /// <param name="bearerKey">The agent's key, read from its environment variable at the moment of sending, or null.</param>
    Task<AgentSendResult> SendMessageAsync(AgentCard card, AgentMessage message, string? bearerKey, CancellationToken cancellationToken = default);
}
