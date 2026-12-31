using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentOS.Client;

/// <summary>
/// A request to start one execution. Its identity is fixed when it is created, so sending the same request again, after a
/// timeout for example, returns the same execution and never starts a second one.
/// </summary>
public sealed class StartRequest
{
    /// <param name="applicationName">The deployed application to start.</param>
    /// <param name="input">The application's input text.</param>
    /// <param name="executionId">The new execution's id; a random one when omitted.</param>
    /// <param name="idempotencyKey">
    /// The key that makes a repeat safe; derived from the execution id when omitted. A key given here needs an
    /// <paramref name="executionId"/> too: the server remembers the key's decision, not which execution it was for, so a
    /// repeat must name the same one.
    /// </param>
    /// <param name="correlationId">Ties the execution to the caller's own work; the execution id when omitted.</param>
    public StartRequest(string applicationName, string input = "", string? executionId = null, string? idempotencyKey = null, string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ArgumentNullException.ThrowIfNull(input);
        if (idempotencyKey is not null && string.IsNullOrWhiteSpace(executionId))
        {
            throw new ArgumentException("An idempotency key needs an execution id, so that a repeat names the same execution.", nameof(idempotencyKey));
        }

        ApplicationName = applicationName;
        Input = input;
        ExecutionId = string.IsNullOrWhiteSpace(executionId) ? "exec-" + Guid.NewGuid().ToString("n") : executionId;
        IdempotencyKey = idempotencyKey ?? "start:" + ExecutionId;
        CorrelationId = correlationId ?? ExecutionId;
    }

    public string ApplicationName { get; }

    public string Input { get; }

    public string ExecutionId { get; }

    public string IdempotencyKey { get; }

    public string CorrelationId { get; }
}

/// <summary>An execution as the server last recorded it.</summary>
public sealed record Execution(string Id, string Tenant, string ApplicationName, string Phase, long Revision, string Input)
{
    /// <summary>
    /// How the outcome of an ended execution stands: <c>Accepted</c>, <c>Rejected</c>, <c>Inconclusive</c> or <c>NotEvaluated</c>
    /// (ADR-0063, point 4). Null while it runs, and from a server that does not send it.
    /// </summary>
    public string? Acceptance { get; init; }

    /// <summary>The outcome and the artifact version that is it, or null when the execution recorded none.</summary>
    public DeclaredOutcome? Outcome { get; init; }

    [JsonIgnore]
    public bool HasEnded => Phase != "Running";

    [JsonIgnore]
    public bool Succeeded => Phase == "Completed";
}

/// <summary>The outcome an execution must reach.</summary>
/// <param name="Contract">Null when the outcome has no contract, so nothing judges it.</param>
/// <param name="Artifact">The version that is the outcome, or null while its work item has published nothing.</param>
public sealed record DeclaredOutcome(string Name, string WorkItem, string? Contract, OutcomeArtifact? Artifact);

/// <summary>One published version of a work item's artifact, with the SHA-256 of its content.</summary>
public sealed record OutcomeArtifact(string WorkItem, int Version, string ContentHash);

/// <summary>
/// How the outcome of an execution stands and what that rests on (ADR-0063, points 4, 8 and 9). It says what is wrong. It names no
/// work item to blame and proposes no repair.
/// </summary>
/// <param name="Acceptance">See <see cref="Execution.Acceptance"/>.</param>
/// <param name="NotPassed">The mandatory criteria that did not pass.</param>
/// <param name="Criteria">Every criterion that ran on the outcome's current version. Empty when that version was not judged.</param>
/// <param name="FedBy">Every version that fed the outcome, directly or through other work, nearest first.</param>
/// <param name="Cause"><c>Unknown</c> for a rejected outcome, because an evaluator says what is wrong and not why. Otherwise null.</param>
public sealed record OutcomeReport(
    string ExecutionId,
    long Revision,
    string Phase,
    string? Acceptance,
    DeclaredOutcome? Outcome,
    IReadOnlyList<string> NotPassed,
    IReadOnlyList<OutcomeCriterion> Criteria,
    IReadOnlyList<OutcomeSource> FedBy,
    string? Cause);

/// <summary>One criterion's result. <see cref="Operator"/> and <see cref="Threshold"/> are null when it could not run.</summary>
/// <param name="Judge">
/// The offering of the model that was asked, whose own words <paramref name="Rationale"/> may then be: untrusted text. Null when the
/// server checked the criterion itself or could not run it.
/// </param>
public sealed record OutcomeCriterion(
    string Criterion,
    string Outcome,
    bool Mandatory,
    decimal? Score,
    string? Operator,
    decimal? Threshold,
    decimal? Confidence,
    string? Judge,
    string? Rationale,
    IReadOnlyList<string> Evidence);

/// <param name="ReadBy">The work items that read this version on its way to the outcome.</param>
public sealed record OutcomeSource(string WorkItem, int Version, string ContentHash, IReadOnlyList<string> ReadBy);

/// <summary>One admission stage a command passed through, and what it decided.</summary>
public sealed record AdmissionStageResult(string Stage, string Rule, string Outcome);

/// <summary>An admitted start. <see cref="Duplicate"/> means an earlier request had already started this execution.</summary>
public sealed record StartResult(Execution Execution, bool Duplicate, string DecidingStage, string Rule, IReadOnlyList<AdmissionStageResult> Trace);

/// <summary>One recorded event of an execution. <see cref="Sequence"/> orders it and is the position to resume after.</summary>
public sealed record ExecutionEvent(
    string Id,
    string Type,
    long Sequence,
    DateTimeOffset OccurredAt,
    string Actor,
    string Origin,
    string CorrelationId,
    string? CausationId,
    JsonElement Payload)
{
    /// <summary>Whether this event ended the execution.</summary>
    [JsonIgnore]
    public bool EndsExecution => Type is "Execution.Completed" or "Execution.Failed" or "Execution.Cancelled";
}

/// <summary>
/// How an execution ended. <see cref="EndEvent"/> is the event that ended it, whose payload holds the reason of a failure;
/// it is null when the caller asked to follow from that event or later.
/// </summary>
public sealed record ExecutionOutcome(Execution Execution, ExecutionEvent? EndEvent)
{
    public bool Succeeded => Execution.Succeeded;
}

/// <summary>A question an agent asked a person during an execution (ADR-0056, decisions 13 and 14).</summary>
public sealed record ExecutionQuestion(
    string Id,
    string WorkItemName,
    string Asker,
    string Text,
    IReadOnlyList<string> Choices,
    string Role,
    bool Answered,
    string? Answer = null,
    string? Answerer = null);

/// <summary>The questions of an execution visible to the calling principal.</summary>
public sealed record QuestionList(string ExecutionId, long Revision, IReadOnlyList<ExecutionQuestion> Questions);

/// <summary>An admitted answer to a question. <see cref="Duplicate"/> means an earlier request with the same key already answered it.</summary>
public sealed record AnswerQuestionResult(Execution Execution, bool Duplicate, string DecidingStage, string Rule, IReadOnlyList<AdmissionStageResult> Trace);

/// <summary>
/// A command parked until a person holding <see cref="Role"/> decides it (ADR-0056, decisions 1, 13 and 14). The server
/// shows it only to callers who hold the role and whose access covers the execution.
/// </summary>
/// <param name="Id">The approval's id within its execution, such as <c>approval-1</c>.</param>
/// <param name="WorkItemName">The step that issued the command, when the command names one.</param>
/// <param name="Requester">The principal that issued the parked command.</param>
/// <param name="CommandType">The parked command's type: the action asked for, such as <c>PublishArtifact</c>.</param>
/// <param name="Target">What the command acts on, such as <c>execution:exec-1</c>.</param>
/// <param name="Arguments">The command's arguments exactly as they will be admitted if approved.</param>
/// <param name="Stage">The admission stage whose rule asked for approval: <c>Autonomy</c> or <c>Policy</c>.</param>
/// <param name="Rule">The rule that asked for approval.</param>
/// <param name="Role">The role whose holders may decide.</param>
/// <param name="Status"><c>pending</c>, <c>approved</c>, <c>refused</c> or <c>expired</c>.</param>
/// <param name="Deadline">When it expires with no decision; it is never approved by default.</param>
/// <param name="Decider">Who decided it, once decided.</param>
/// <param name="Reason">The decider's reason, if one was given.</param>
public sealed record ExecutionApproval(
    string Id,
    string? WorkItemName,
    string Requester,
    string CommandType,
    string Target,
    JsonElement Arguments,
    string Stage,
    string Rule,
    string Role,
    string Status,
    DateTimeOffset? Deadline = null,
    string? Decider = null,
    string? Reason = null)
{
    /// <summary>Whether it still waits for a decision.</summary>
    public bool IsPending => Status == "pending";

    /// <summary>The tool call asked for, when the command is one: the tool and everything it will be sent. Null for any other command.</summary>
    [JsonIgnore]
    public RequestedToolCall? ToolCall =>
        CommandType == "InvokeCapability" && Arguments.ValueKind == JsonValueKind.Object && Text("capability") is { } tool
            ? new RequestedToolCall(tool, Text("effectClass") ?? "", Text("argumentsJson"))
            : null;

    private string? Text(string name) => Arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>A tool call that waits, or waited, for a person's approval.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="EffectClass">What the tool is declared to do, such as <c>write.external</c>.</param>
/// <param name="ArgumentsJson">
/// The arguments, as the one JSON object that is sent if the call is approved. Characters that a reader cannot see are written as codes.
/// Null for a call that was asked for before arguments were kept: they are not known.
/// </param>
public sealed record RequestedToolCall(string Tool, string EffectClass, string? ArgumentsJson);

/// <summary>The approvals of an execution that the calling principal may decide.</summary>
public sealed record ApprovalList(string ExecutionId, long Revision, IReadOnlyList<ExecutionApproval> Approvals);

/// <summary>An admitted decision on an approval. <see cref="Duplicate"/> means an earlier request with the same key already decided it.</summary>
public sealed record DecideApprovalResult(Execution Execution, bool Duplicate, string DecidingStage, string Rule, IReadOnlyList<AdmissionStageResult> Trace);

/// <summary>One live part of a model's answer as it is written (ADR-0057, decision 7). Preview only, never journaled.</summary>
public sealed record ModelOutputPart(string WorkItemName, string CallKey, int Attempt, int Offset, string Text);

/// <summary>A streamed attempt broke before finishing; drop any text received for that attempt (ADR-0057, decision 6).</summary>
public sealed record ModelOutputReset(string WorkItemName, string CallKey, int Attempt);

/// <summary>Callbacks for live model output when opting in with <c>?output=true</c> (ADR-0057, decision 7).</summary>
public sealed record OutputHandlers(
    Func<ModelOutputPart, CancellationToken, ValueTask>? OnPart = null,
    Func<ModelOutputReset, CancellationToken, ValueTask>? OnReset = null);
