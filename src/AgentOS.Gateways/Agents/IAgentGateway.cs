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

/// <summary>One part of an artifact returned by an external agent (ADR-0055).</summary>
/// <param name="Kind">Part kind: <c>text</c> for text parts, or <c>file</c>, <c>raw</c>, <c>url</c>, <c>data</c>, or <c>unknown</c> for non-text parts.</param>
/// <param name="MediaType">The media type the agent declared for the part, or null when omitted.</param>
/// <param name="Text">The text content when <see cref="Kind"/> is <c>text</c>; null for non-text parts.</param>
public sealed record AgentArtifactPart(string Kind, string? MediaType, string? Text);

/// <summary>One artifact returned by a completed external task or direct reply (ADR-0055).</summary>
public sealed record AgentArtifact(string? ArtifactId, string? Name, IReadOnlyList<AgentArtifactPart> Parts);

/// <summary>
/// What the external agent answered: its task and the task's state, or a direct reply with no task, together with any
/// artifacts returned. States are A2A's (TASK_STATE_COMPLETED and so on); see <see cref="A2ATaskStates"/>.
/// </summary>
public sealed record AgentSendResult(
    string? TaskId,
    string? State,
    string? ReplyText,
    IReadOnlyList<AgentArtifact>? Artifacts = null);

/// <summary>
/// An external agent could not be reached or answered with an error. The message never holds a key. <see cref="Definite"/> is
/// true when the agent answered, so the outcome is known (it refused, or sent something unusable); false when the request may or
/// may not have reached it, such as a lost connection or a timeout.
/// </summary>
public sealed class AgentGatewayException(string message, bool definite = true) : Exception(message)
{
    public bool Definite { get; } = definite;
}

/// <summary>
/// Reaches agents outside AgentOS (ADR-0055, point 4). Admission and the runtime depend on this port, so another agent protocol is
/// a new implementation, not a change to them. An A2A call made anywhere else is a review finding.
/// </summary>
/// <summary>A2A 1.0 task states, and which of them end a task or interrupt it to ask for something.</summary>
public static class A2ATaskStates
{
    public const string Submitted = "TASK_STATE_SUBMITTED";
    public const string Working = "TASK_STATE_WORKING";
    public const string Completed = "TASK_STATE_COMPLETED";
    public const string Failed = "TASK_STATE_FAILED";
    public const string Canceled = "TASK_STATE_CANCELED";
    public const string Rejected = "TASK_STATE_REJECTED";
    public const string InputRequired = "TASK_STATE_INPUT_REQUIRED";
    public const string AuthRequired = "TASK_STATE_AUTH_REQUIRED";

    /// <summary>The task is over: completed, failed, canceled or rejected.</summary>
    public static bool IsTerminal(string? state) => state is Completed or Failed or Canceled or Rejected;

    /// <summary>The task waits for input or authorization, which AgentOS never gives (ADR-0055).</summary>
    public static bool IsInterrupted(string? state) => state is InputRequired or AuthRequired;
}

public interface IAgentGateway
{
    Task<AgentCard> ReadCardAsync(Uri cardUrl, CancellationToken cancellationToken = default);

    /// <param name="bearerKey">The agent's key, read from its environment variable at the moment of sending, or null.</param>
    Task<AgentSendResult> SendMessageAsync(AgentCard card, AgentMessage message, string? bearerKey, CancellationToken cancellationToken = default);

    /// <summary>The task's current state, as the agent reports it.</summary>
    Task<AgentSendResult> GetTaskAsync(AgentCard card, string taskId, string? bearerKey, CancellationToken cancellationToken = default);

    /// <summary>Asks the agent to cancel the task, and returns the state it then reports.</summary>
    Task<AgentSendResult> CancelTaskAsync(AgentCard card, string taskId, string? bearerKey, CancellationToken cancellationToken = default);
}
