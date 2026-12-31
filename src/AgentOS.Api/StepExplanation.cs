using System.Text.Json;
using System.Text.RegularExpressions;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Api;

/// <summary>
/// Why one step did what it did (Runtime §14). Everything comes from what the execution recorded, never from the application
/// deployed now, so a later deployment does not change the answer. It has no times, so a resumed execution explains itself
/// exactly as one that was not interrupted; the event at each <c>sequence</c> has them.
/// </summary>
/// <param name="Agent">The agent the step runs for; null when the step has not begun or was recorded without one.</param>
/// <param name="Outcome">Null while the step is open.</param>
/// <param name="SplitFrom">The work item this one was split off from, if any.</param>
/// <param name="Read">The artifact versions the step pinned when it began.</param>
public sealed record StepExplanation(
    string ExecutionId,
    long Revision,
    string WorkItem,
    string? Agent,
    string? Outcome,
    string? SplitFrom,
    IReadOnlyList<ArtifactVersion> Read,
    OfferingChoice? Offering,
    IReadOnlyList<ModelCallSummary> ModelCalls,
    IReadOnlyList<ToolCallSummary> ToolCalls,
    IReadOnlyList<CommandDecision> Commands,
    IReadOnlyList<GateResult> Gates,
    IReadOnlyList<ArtifactVersion> Published,
    IReadOnlyList<QuestionSummary>? Questions = null,
    IReadOnlyList<ApprovalSummary>? Approvals = null);

/// <summary>One question asked of a person during the step, and who answered it (ADR-0056, decision 15).</summary>
public sealed record QuestionSummary(string Id, string Asker, string Role, bool Answered, string? Answerer);

/// <summary>
/// One approval the step's command waited for, who decided it, and whether the command then passed when it was checked again
/// (ADR-0056, decision 15). The command's arguments are left out: only callers holding the role see them, through the approvals list.
/// </summary>
/// <param name="Status"><c>pending</c>, <c>approved</c>, <c>refused</c> or <c>expired</c>.</param>
/// <param name="DecidedAt">The sequence of the <c>Approval.Decided</c> event; its time is on that event. Null until decided.</param>
/// <param name="Readmitted">For an approved request, whether the command passed admission again; null otherwise, or until it was checked.</param>
/// <param name="Tool">The tool, when the command is a tool call.</param>
/// <param name="ArgumentsWithheld">True for a tool call that has arguments, because they are left out here (ADR-0064, point 6).</param>
public sealed record ApprovalSummary(
    string Id, string CommandType, string Stage, string Rule, string Role, string Status, string? Decider, long? DecidedAt, string? Reason, bool? Readmitted,
    string? Tool = null, bool ArgumentsWithheld = false);

public sealed record ArtifactVersion(string WorkItem, int Version, string ContentHash);

/// <summary>The offering of the step's latest model call, or the one allocated when it has made none.</summary>
/// <param name="ChosenBy"><c>selection</c> when the runtime chose it by requirements, <c>pinned</c> when the host named it.</param>
/// <param name="Reason">For a selection, the record made when it was chosen: requirements, candidates and why others were excluded.</param>
public sealed record OfferingChoice(string? Id, string ChosenBy, string? Profile, JsonElement? Reason);

/// <param name="Read">The artifact versions this call read.</param>
/// <param name="Messages">The space messages this call read, by sequence number.</param>
public sealed record ModelCallSummary(
    int Turn, string Offering, bool Answered, int FailedAttempts, decimal? ReservedUsd, decimal? ActualUsd,
    IReadOnlyList<ArtifactVersion> Read, IReadOnlyList<MessageRead> Messages);

public sealed record MessageRead(string Space, int Sequence, string? Sender);

/// <param name="Tool">Null when the model asked for something that is not a tool's name, because that is its own text.</param>
/// <param name="Approval">The id of the newest approval the call asked for, if any; it is in the list of approvals.</param>
/// <param name="ArgumentsWithheld">True when the arguments are recorded. Only holders of the approver's role see them, through the approvals list (ADR-0064, point 6).</param>
public sealed record ToolCallSummary(string? Tool, string EffectClass, int? Status, string? Approval = null, bool ArgumentsWithheld = false);

/// <summary>One command about the step and the kernel's decision on it.</summary>
/// <param name="Sequence">Its event in the execution's log; null for one refused before the execution was read.</param>
public sealed record CommandDecision(long? Sequence, string Command, string Issuer, string Origin, bool Admitted, string DecidingStage, string Rule);

/// <param name="Outcome">Null when the gate has not decided on this draft.</param>
public sealed record GateResult(int Draft, string? Contract, string? Outcome, IReadOnlyList<string> NotPassed, IReadOnlyList<CriterionResult> Criteria);

/// <param name="Rationale">Null when a model wrote it; <paramref name="RationaleWithheld"/> is then true.</param>
public sealed record CriterionResult(
    string Criterion, string Outcome, bool Mandatory, decimal? Score, decimal? Confidence, string? Rationale, bool RationaleWithheld,
    IReadOnlyList<EvidenceItem> Evidence, IReadOnlyList<ModelCallSummary> Evaluations);

/// <summary>
/// One piece of evidence. Evidence that quotes the draft has no <see cref="Text"/>: <see cref="DraftStart"/> and
/// <see cref="Length"/> say which characters of the draft it is about.
/// </summary>
public sealed record EvidenceItem(string? Text, string? Kind, int? DraftStart, int? Length);

/// <summary>
/// Builds a <see cref="StepExplanation"/>. Prompt, answer and tool text are left out (the caller may read those as events):
/// text is shown only where the runtime is known to have written it, so anything new is withheld until it is added here.
/// </summary>
public static partial class StepExplainer
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyDictionary<string, string> CommandOf = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [EventTypes.ArtifactPublished] = CommandTypes.PublishArtifact,
        [EventTypes.ModelCallIntentRecorded] = CommandTypes.BeginModelCall,
        [EventTypes.ModelCallCompleted] = CommandTypes.CompleteModelCall,
        [EventTypes.ModelCallFailed] = CommandTypes.RecordModelCallFailure,
        [EventTypes.StepStarted] = CommandTypes.BeginStep,
        [EventTypes.StepCompleted] = CommandTypes.CompleteStep,
        [EventTypes.AllocationMade] = CommandTypes.Allocate,
        [EventTypes.AllocationInfeasible] = CommandTypes.Allocate,
        [EventTypes.CapabilityInvocationRecorded] = CommandTypes.InvokeCapability,
        [EventTypes.CapabilityInvocationStarted] = CommandTypes.BeginCapabilityInvocation,
        [EventTypes.CapabilityInvocationCompleted] = CommandTypes.CompleteCapabilityInvocation,
        [EventTypes.SpaceInteractionPosted] = CommandTypes.PostInteraction,
        [EventTypes.QualityVerdictRecorded] = CommandTypes.RecordQualityVerdict,
        [EventTypes.GateDecided] = CommandTypes.RecordGateVerdict,
        [EventTypes.OutcomeDecided] = CommandTypes.RecordOutcomeVerdict,
        [EventTypes.ArtifactIntegrityFailed] = CommandTypes.RecordArtifactIntegrityFailure,
        [EventTypes.WorkItemSplit] = CommandTypes.ProposeSplit,
        [EventTypes.WorkItemRepair] = CommandTypes.ProposeRepair,
        [EventTypes.DelegationProposed] = CommandTypes.Delegate,
        [EventTypes.DelegationAccepted] = CommandTypes.AcceptDelegation,
        [EventTypes.ToolAnswerRecorded] = CommandTypes.RecordToolAnswer,
        [EventTypes.CommandRunRequested] = CommandTypes.RunCommand,
        [EventTypes.CommandRunStarted] = CommandTypes.BeginCommandRun,
        [EventTypes.CommandRunCompleted] = CommandTypes.CompleteCommandRun,
        [EventTypes.QuestionAsked] = CommandTypes.AskQuestion,
        [EventTypes.QuestionAnswered] = CommandTypes.AnswerQuestion,
        [EventTypes.ExecutionFailed] = CommandTypes.FailExecution,
    };

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ToolName();

    /// <summary>Evidence the built-in evaluators write themselves, from ids, counts and the deployment's own terms.</summary>
    [GeneratedRegex(@"^(Valid finding ids: (none|c\d+(, c\d+)*…?)|Length \d+ of at most \d+|Missing: .*)$", RegexOptions.Singleline)]
    private static partial Regex RuntimeEvidence();

    /// <param name="tenantRejections">Rejections of the execution's tenant that are not in the execution's own log.</param>
    /// <returns>Null when the execution recorded nothing about <paramref name="workItem"/>.</returns>
    public static StepExplanation? Explain(
        ExecutionState state, IReadOnlyList<EventEnvelope> events, IReadOnlyList<EventEnvelope> tenantRejections, string workItem)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(tenantRejections);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem);

        // Events committed after the state was read are left for the next call, so one answer describes one revision.
        var about = events.Where(item => item.Sequence <= state.Revision).Where(item => IsAbout(item, state, workItem)).ToArray();
        var split = state.SplitItems?.FirstOrDefault(item => item.WorkItemName == workItem);
        if (about.Length == 0 && split is null)
        {
            return null;
        }

        var step = state.Steps.FirstOrDefault(journal => journal.WorkItemName == workItem);
        var agent = step?.Agent ?? split?.Agent;
        var decisions = about.Select(item => Decision(item, item.Sequence))
            .Concat(tenantRejections
                .Where(item => item.ExecutionId == state.Id && agent is not null && item.Actor.Id.Value == agent && IsAbout(item, state, workItem))
                .Select(item => Decision(item, null)))
            .ToArray();

        return new StepExplanation(
            state.Id.Value,
            state.Revision,
            workItem,
            agent,
            step?.Outcome,
            split?.Parent,
            Versions(step?.Inputs),
            Offering(state, about, workItem),
            Calls(state, workItem),
            (state.CapabilityCalls ?? []).Where(call => call.WorkItemName == workItem)
                .Select(call => new ToolCallSummary(
                    Named(call.Capability), call.EffectClass, call.Status,
                    (state.Approvals ?? []).LastOrDefault(approval => approval.Command.Payload is InvokeCapabilityPayload parked
                        && parked.WorkItemName == workItem && parked.IdempotencyKey == call.IdempotencyKey)?.Id,
                    call.ArgumentsJson is not null)).ToArray(),
            decisions,
            Gates(state, workItem),
            state.Artifacts.Where(artifact => artifact.WorkItemName == workItem)
                .Select(artifact => new ArtifactVersion(artifact.WorkItemName, artifact.Version, artifact.ContentHash)).ToArray(),
            (state.Questions ?? []).Where(question => question.WorkItemName == workItem)
                .Select(question => new QuestionSummary(question.Id, question.Asker, question.Role, question.IsAnswered, question.Answerer)).ToArray(),
            Approvals(state, events, workItem));
    }

    /// <summary>The approvals asked for by the step's commands, with their decision and the re-check after an approval (ADR-0056, decision 15).</summary>
    private static ApprovalSummary[] Approvals(ExecutionState state, IReadOnlyList<EventEnvelope> events, string workItem)
    {
        var known = events.Where(item => item.Sequence <= state.Revision).ToArray();
        return (state.Approvals ?? []).Where(approval => ApprovalWorkItem(approval) == workItem).Select(approval =>
        {
            long? decidedAt = null;
            foreach (var item in known.Where(item => item.Type == EventTypes.ApprovalDecided))
            {
                using var payload = JsonDocument.Parse(item.PayloadJson);
                if (Text(payload.RootElement, "approvalId") == approval.Id)
                {
                    decidedAt = item.Sequence;
                    break;
                }
            }

            // The kernel re-admits an approved command under the id 'approval-resumed-<approval id>'.
            bool? readmitted = approval.Status != ApprovalStatus.Approved
                ? null
                : known.FirstOrDefault(item => item.CausationId == "approval-resumed-" + approval.Id) is { } resumed
                    ? resumed.Type != EventTypes.CommandRejected
                    : null;
            return new ApprovalSummary(
                approval.Id, approval.Command.Type, approval.Stage, approval.Rule, approval.Role, ExecutionApi.StatusName(approval.Status),
                approval.Decider, decidedAt, approval.Reason, readmitted,
                (approval.Command.Payload as InvokeCapabilityPayload)?.Capability is { } tool ? Named(tool) : null,
                approval.Command.Payload is InvokeCapabilityPayload { ArgumentsJson: not null });
        }).ToArray();
    }

    /// <summary>A tool's name, or null for what is not one: a model may put its own text there.</summary>
    private static string? Named(string tool) => ToolName().IsMatch(tool) ? tool : null;

    private static string? ApprovalWorkItem(ApprovalRequest approval)
    {
        var arguments = JsonSerializer.SerializeToElement(approval.Command.Payload, approval.Command.Payload.GetType(), PayloadJson);
        return arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("workItemName", out var named) && named.ValueKind == JsonValueKind.String
            ? named.GetString()
            : null;
    }

    /// <summary>
    /// Whether an event is about a work item: its payload names the item, or a model evaluation of its gate. A rejection's
    /// payload names only its command, whose id the runtime ends with the execution and the work item. A request for approval names the
    /// approval, whose command names the item.
    /// </summary>
    private static bool IsAbout(EventEnvelope item, ExecutionState state, string workItem)
    {
        var execution = state.Id;
        using var payload = JsonDocument.Parse(item.PayloadJson);
        if (item.Type == EventTypes.ApprovalRequested && Text(payload.RootElement, "approvalId") is { } asked
            && state.Approvals?.FirstOrDefault(approval => approval.Id == asked) is { } request)
        {
            return ApprovalWorkItem(request) == workItem;
        }

        var named = Text(payload.RootElement, "workItemName") ?? Text(payload.RootElement, "workItem") ?? Text(payload.RootElement, "parent");
        return named is not null
            ? named == workItem || named.StartsWith(workItem + "#gate:", StringComparison.Ordinal)
            : item.CausationId.EndsWith("-" + execution.Value + "-" + workItem, StringComparison.Ordinal)
                || (item.CausationId.StartsWith("allocate-" + workItem + "-", StringComparison.Ordinal)
                    && item.CausationId.EndsWith("-execution-" + execution.Value, StringComparison.Ordinal));
    }

    private static CommandDecision Decision(EventEnvelope item, long? sequence)
    {
        if (item.Type == EventTypes.ApprovalRequested)
        {
            // A parked command is not applied: it waits at approval routing for a person (ADR-0056, decision 1).
            using var parked = JsonDocument.Parse(item.PayloadJson);
            return new CommandDecision(sequence, Text(parked.RootElement, "commandType") ?? item.Type, item.Actor.Id.Value, item.Actor.Origin.ToString(),
                false, nameof(AdmissionStage.ApprovalRouting), Text(parked.RootElement, "rule") ?? "");
        }

        if (item.Type != EventTypes.CommandRejected)
        {
            // An event is written only by a command that every stage let through (ADR-0003).
            return new CommandDecision(sequence, CommandOf.GetValueOrDefault(item.Type, item.Type), item.Actor.Id.Value, item.Actor.Origin.ToString(),
                true, nameof(AdmissionStage.Apply), "applied");
        }

        using var payload = JsonDocument.Parse(item.PayloadJson);
        return new CommandDecision(sequence, Text(payload.RootElement, "commandType") ?? item.Type, item.Actor.Id.Value, item.Actor.Origin.ToString(),
            false, Text(payload.RootElement, "stage") ?? "", Text(payload.RootElement, "rule") ?? "");
    }

    private static OfferingChoice? Offering(ExecutionState state, IReadOnlyList<EventEnvelope> about, string workItem)
    {
        var used = state.ModelCallOf(workItem)?.OfferingId;
        foreach (var item in about.Reverse().Where(item => item.Type is EventTypes.AllocationMade or EventTypes.AllocationInfeasible))
        {
            using var payload = JsonDocument.Parse(item.PayloadJson);
            var chosen = Text(payload.RootElement, "offeringId");
            if (used is null || chosen == used)
            {
                return new OfferingChoice(chosen, "selection", Text(payload.RootElement, "profile"), Record(Text(payload.RootElement, "record")));
            }
        }

        return used is null ? null : new OfferingChoice(used, "pinned", null, null);
    }

    private static JsonElement? Record(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ModelCallSummary[] Calls(ExecutionState state, string journalName) =>
        state.ModelCalls.Where(call => call.WorkItemName == journalName).OrderBy(call => call.Turn)
            .Select(call => new ModelCallSummary(
                call.Turn, call.OfferingId, call.Content is not null, call.FailedAttempts, call.ReservedUsd, call.ActualUsd, Versions(call.Inputs),
                (call.Reads ?? []).Select(read => new MessageRead(read.Space, read.Sequence,
                    state.Interactions?.FirstOrDefault(message => message.Space == read.Space && message.Sequence == read.Sequence)?.Sender)).ToArray()))
            .ToArray();

    private static GateResult[] Gates(ExecutionState state, string workItem)
    {
        var verdicts = (state.Verdicts ?? []).Where(verdict => verdict.WorkItemName == workItem).ToArray();
        var decided = (state.GateVerdicts ?? []).Where(gate => gate.WorkItemName == workItem).ToDictionary(gate => gate.Draft);
        return verdicts.Select(verdict => verdict.Draft).Concat(decided.Keys).Distinct().Order()
            .Select(draft =>
            {
                var gate = decided.GetValueOrDefault(draft);
                var text = state.ModelCalls.FirstOrDefault(call => call.WorkItemName == workItem && call.Turn == draft)?.Content ?? "";
                return new GateResult(draft, gate?.Contract, gate?.Outcome, gate?.NotPassed ?? [],
                    verdicts.Where(verdict => verdict.Draft == draft).Select(verdict => Criterion(state, verdict, text)).ToArray());
            })
            .ToArray();
    }

    private static CriterionResult Criterion(ExecutionState state, QualityVerdict verdict, string draft)
    {
        var evaluations = Calls(state, $"{verdict.WorkItemName}#gate:{verdict.Criterion}:{verdict.Draft}");
        // Once a model has judged the criterion, its rationale may be that model's answer.
        var withheld = evaluations.Length > 0 && !string.IsNullOrEmpty(verdict.Rationale);
        return new CriterionResult(
            verdict.Criterion, verdict.Outcome, verdict.Mandatory, verdict.Score, verdict.Confidence,
            withheld ? null : verdict.Rationale, withheld, verdict.Evidence.Select(item => Evidence(item, draft)).ToArray(), evaluations);
    }

    private static EvidenceItem Evidence(string item, string draft)
    {
        if (RuntimeEvidence().IsMatch(item))
        {
            return new EvidenceItem(item, null, null, null);
        }

        const string Uncited = "Uncited: ";
        if (!item.StartsWith(Uncited, StringComparison.Ordinal))
        {
            return new EvidenceItem(null, null, null, null);
        }

        // Long evidence is cut and ends with an ellipsis, so only what is before it is looked for.
        var quoted = item[Uncited.Length..];
        var start = draft.IndexOf(quoted, StringComparison.Ordinal);
        if (start < 0 && quoted.EndsWith('…'))
        {
            quoted = quoted[..^1];
            start = draft.IndexOf(quoted, StringComparison.Ordinal);
        }

        return start < 0 ? new EvidenceItem(null, "Uncited", null, null) : new EvidenceItem(null, "Uncited", start, quoted.Length);
    }

    private static ArtifactVersion[] Versions(IReadOnlyList<ArtifactReference>? references) =>
        (references ?? []).Select(reference => new ArtifactVersion(reference.WorkItemName, reference.Version, reference.ContentHash)).ToArray();

    private static string? Text(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
