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
    [JsonIgnore]
    public bool HasEnded => Phase != "Running";

    [JsonIgnore]
    public bool Succeeded => Phase == "Completed";
}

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

/// <summary>One live part of a model's answer as it is written (ADR-0057, decision 7). Preview only, never journaled.</summary>
public sealed record ModelOutputPart(string WorkItemName, string CallKey, int Attempt, int Offset, string Text);

/// <summary>A streamed attempt broke before finishing; drop any text received for that attempt (ADR-0057, decision 6).</summary>
public sealed record ModelOutputReset(string WorkItemName, string CallKey, int Attempt);

/// <summary>Callbacks for live model output when opting in with <c>?output=true</c> (ADR-0057, decision 7).</summary>
public sealed record OutputHandlers(
    Func<ModelOutputPart, CancellationToken, ValueTask>? OnPart = null,
    Func<ModelOutputReset, CancellationToken, ValueTask>? OnReset = null);
