using AgentOS.Abstractions;

namespace AgentOS.Kernel.State;

/// <summary>One immutable output of a work item, recorded with the offering that produced it.</summary>
/// <summary>
/// One immutable version of a work item's artifact (ADR-0041). <see cref="ContentHash"/> is the SHA-256 of the content
/// unless a stored hash is given, which is then checked by <see cref="ArtifactHash.Verify"/> before the content is used.
/// </summary>
/// <param name="Format"><see cref="ArtifactFormats.Json"/> when the content fits its declared type and is JSON (ADR-0065), else null.</param>
public sealed record PublishedArtifact(
    string WorkItemName, string ArtifactType, string OfferingId, string Content, int Version = 1, string? Hash = null, string? Format = null)
{
    public string ContentHash { get; } = Hash ?? ArtifactHash.Of(Content);
}

/// <summary>SHA-256 of artifact content, as lowercase hex over its UTF-8 bytes (ADR-0041).</summary>
public static class ArtifactHash
{
    public static string Of(string content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    /// <summary>Refuses content whose stored hash does not match it, so a changed artifact is never used as an input.</summary>
    public static void Verify(PublishedArtifact artifact)
    {
        var observed = Of(artifact.Content);
        if (observed != artifact.ContentHash)
        {
            throw new ArtifactIntegrityException(artifact, observed);
        }
    }
}

/// <summary>
/// A stored version whose content no longer hashes to the hash it carries (ADR-0041). The content is not used; the
/// read is recorded so the failure has evidence.
/// </summary>
public sealed class ArtifactIntegrityException(PublishedArtifact artifact, string observedHash) : InvalidOperationException(
    $"Artifact '{artifact.WorkItemName}' version {artifact.Version} fails its content hash and is not used.")
{
    public string WorkItemName { get; } = artifact.WorkItemName;

    public int Version { get; } = artifact.Version;

    public string ExpectedHash { get; } = artifact.ContentHash;

    public string ObservedHash { get; } = observedHash;
}

/// <summary>
/// A model call for one work item. <see cref="Content"/> is null until the response is recorded.
/// Recovery reuses a recorded response and does not send the call again (ADR-0014).
/// <see cref="FailedAttempts"/> counts attempts that failed, durably, so a call that keeps failing
/// ends its execution instead of being retried on every resume; <see cref="LastFailure"/> says why.
/// <see cref="RequestedBy"/> is the original caller, even if a different principal records the reply
/// or the assignment changes hands. A legacy call may have no known caller.
/// </summary>
public sealed record ModelCallJournal(
    string WorkItemName, string OfferingId, string IdempotencyKey, string? Content, int FailedAttempts = 0, string? LastFailure = null,
    decimal? ReservedUsd = null, decimal? ActualUsd = null, int Turn = 1, IReadOnlyList<ModelToolRequest>? ToolRequests = null,
    IReadOnlyList<ArtifactReference>? Inputs = null, IReadOnlyList<InteractionReference>? Reads = null,
    long? ReservedTokens = null, long? ActualTokens = null, PrincipalId? RequestedBy = null);

/// <summary>
/// A capability (tool) call for one work item. <see cref="Status"/> and <see cref="Body"/> are null until the
/// answer is recorded. Recovery reuses a recorded answer and does not send the call again (ADR-0014, ADR-0039).
/// <see cref="ArgumentsJson"/> is what is sent, and <see cref="Sending"/> says whether sending has begun (ADR-0064, points 2 and 3). Both
/// are null for a call the runtime answered itself, and for one admitted before they were kept.
/// </summary>
public sealed record CapabilityCallJournal(
    string WorkItemName, string Capability, string EffectClass, string IdempotencyKey, int? Status = null, string? Body = null,
    string? ArgumentsJson = null, bool? Sending = null);

/// <summary>A collaboration space for one execution: its name, its pattern and its members (ADR-0042).</summary>
public sealed record SpaceDefinition(string Name, string Pattern, IReadOnlyList<string> Members);

/// <summary>
/// One interaction in a space's conversation (ADR-0042). <see cref="Sequence"/> counts within its space, from 1.
/// </summary>
public sealed record Interaction(string Space, int Sequence, string Sender, string Recipient, string Kind, string Content, ArtifactReference? Artifact = null);

/// <summary>One criterion's result on one draft of a work item, by its turn (ADR-0031, ADR-0044).</summary>
public sealed record QualityVerdict(
    string WorkItemName, int Draft, string Criterion, string Outcome, bool Mandatory,
    decimal? Score, decimal? Confidence, string? Rationale, IReadOnlyList<string> Evidence)
{
    public bool Passed => Outcome == QualityOutcomes.Passed;
}

/// <summary>A gate's verdict on one draft of a work item: its contract's outcome and the mandatory criteria that did not pass (ADR-0044).</summary>
public sealed record GateVerdict(string WorkItemName, int Draft, string Contract, string Outcome, IReadOnlyList<string> NotPassed)
{
    public bool Passed => Outcome == QualityOutcomes.Passed;
}

/// <summary>
/// The outcome contract's verdict on one version of the outcome's artifact, with the mandatory criteria that did not pass and the
/// result of every criterion that ran (ADR-0063).
/// </summary>
public sealed record OutcomeVerdict(
    ArtifactReference Artifact, string Contract, string Outcome, IReadOnlyList<string> NotPassed, IReadOnlyList<OutcomeCriterionResult> Results);

/// <summary>
/// One step of a work item. <see cref="Outcome"/> is null while the step is open.
/// A replacement instance continues this step instead of starting another (ADR-0014).
/// </summary>
/// <summary>One step of a work item. <see cref="Inputs"/> are the versions it pinned when it began; a resumed run reads those (ADR-0041).</summary>
/// <remarks><see cref="Agent"/> is the agent the step runs for; only it may split the step's work item (ADR-0043).</remarks>
public sealed record StepJournal(string WorkItemName, int Number, string? Outcome, IReadOnlyList<ArtifactReference>? Inputs = null, string? Agent = null);

/// <summary>
/// A work item created by a split (ADR-0043): its parent, its depth, the agent it runs under, its part of the work, and the
/// siblings it waits for, by their full names.
/// </summary>
public sealed record SplitWorkItem(string WorkItemName, string Parent, int Depth, string Agent, string Instruction, IReadOnlyList<string> After)
{
    /// <summary>A split item's name: its parent's name, a slash, and the child's name.</summary>
    public static string NameOf(string parent, string child) => parent + "/" + child;
}

/// <summary>
/// The work item one admitted repair added (ADR-0063, points 10 to 13). It answers the Failed verdict on the version
/// <see cref="Answers"/>, for all the criteria that failed on it, and publishes the next version of <see cref="Target"/>'s artifact.
/// It runs under <see cref="Agent"/>, the agent that finished the target. <see cref="Round"/> counts the execution's repairs from 1.
/// </summary>
public sealed record RepairWorkItem(
    string WorkItemName, string Target, string Kind, int Round, string Agent, ArtifactReference Answers, IReadOnlyList<string> Criteria)
{
    /// <summary>The origin of the work item (Domain Model §5.2).</summary>
    public const string Origin = "remediation";

    /// <summary>A repair's own name. The language allows no '~' in a name, so it is never the name of a declared work item.</summary>
    public static string NameOf(string target, int round) =>
        target + "~repair-" + round.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// A timer stored with its execution (ADR-0014 rule 6, ADR-0050). <see cref="Purpose"/> is one of <see cref="TimerPurposes"/>.
/// A timer of an execution that has ended stays as it was and never fires.
/// </summary>
public sealed record DurableTimer(string Name, string Purpose, DateTimeOffset DueAt, TimerStatus Status = TimerStatus.Set);

/// <summary>Whether a proposed delegation awaits the delegatee's acceptance, or has taken effect (ADR-0051, rule 5).</summary>
public enum DelegationStatus
{
    Proposed,
    Accepted,
}

/// <summary>
/// One link of a work item's delegation chain (ADR-0051): the delegator, the delegatee, the link's depth in the chain, and the
/// handoff artifacts it names (ADR-0041). Links are journaled in the order they were proposed.
/// </summary>
public sealed record DelegationLink(string WorkItemName, string From, string To, int Depth, DelegationStatus Status, IReadOnlyList<ArtifactReference> Handoff);

/// <summary>
/// How far an external delegation has come (ADR-0055). Requested: admitted, not sent. Sending: the host is about to send it, so
/// whether the agent received it is unknown until a task id is recorded. Running: the agent's task is known and followed.
/// Completed and Failed end it. Held: the outcome is unknown (the reply to the first message was lost), so a person decides;
/// its reservation is kept and the work item gets no second delegation meanwhile.
/// </summary>
public enum ExternalDelegationStatus
{
    Requested,
    Sending,
    Running,
    Completed,
    Failed,
    Held,
}

/// <summary>
/// One hand-over of a work item to an external agent (ADR-0055): the agent and skill, the Agent Card hash it was admitted
/// against, and the price reserved from the money budget.
/// </summary>
public sealed record ExternalDelegation(
    string WorkItemName, string From, string Agent, string Skill, string CardHash, decimal ReservedUsd, ExternalDelegationStatus Status,
    string? TaskId = null, string? TaskState = null, string? Reason = null)
{
    /// <summary>Whether it still holds its work item: not Completed or Failed. A held delegation waits for a person.</summary>
    public bool IsOpen => Status is not (ExternalDelegationStatus.Completed or ExternalDelegationStatus.Failed);
}

/// <summary>
/// A question an agent asked a person from one tool call (ADR-0056, decision 9). <see cref="Role"/> is the role that may answer,
/// from the agent's <c>allow ask by role</c> rule. <see cref="Answer"/> and <see cref="Answerer"/> are set once, by the first answer.
/// </summary>
public sealed record Question(
    string Id, string WorkItemName, string CallKey, string Asker, string Text, IReadOnlyList<string> Choices, string Role,
    string? Answer = null, string? Answerer = null)
{
    public bool IsAnswered => Answer is not null;

    public const string DeadlinePrefix = "question-expiry:";

    public string DeadlineTimerName => DeadlinePrefix + Id;
}

/// <summary>Whether a parked approval request awaits a person's decision, or how it ended (ADR-0056, decisions 1 to 6).</summary>
public enum ApprovalStatus
{
    Pending,
    Approved,
    Refused,
    Expired,
}

/// <summary>
/// A command parked waiting for a person's approval (ADR-0056, decisions 1 to 5). Nothing in <see cref="Command"/> takes
/// effect and nothing is reserved while it is pending. Approving re-admits <see cref="Command"/> from the permission stage
/// for <see cref="CommandHash"/> only, and marks the approval used.
/// </summary>
public sealed record ApprovalRequest(
    string Id,
    CommandEnvelope Command,
    string CommandHash,
    string Stage,
    string Rule,
    string Role,
    ApprovalStatus Status = ApprovalStatus.Pending,
    string? Decider = null,
    string? Reason = null,
    bool Used = false,
    DateTimeOffset? Deadline = null)
{
    public bool IsPending => Status == ApprovalStatus.Pending;

    public const string DeadlinePrefix = "approval-expiry:";

    public string DeadlineTimerName => DeadlinePrefix + Id;

    public const string ResolutionKeyPrefix = "approval-result:";

    public string ResolutionKey => ResolutionKeyPrefix + Command.ExecutionId.Value + ":" + Id;
}

/// <summary>SHA-256 of a parked command's identity and payload, so an approval covers only that exact command (ADR-0056, decision 4).</summary>
public static class ApprovalHash
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static string Of(CommandEnvelope command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var payloadJson = System.Text.Json.JsonSerializer.Serialize(command.Payload, command.Payload.GetType(), Json);
        var canonical = System.Text.Json.JsonSerializer.Serialize(new
        {
            type = command.Type,
            typeVersion = command.TypeVersion,
            subjectKind = command.Target.Kind,
            subjectId = command.Target.Id,
            issuer = command.Issuer.Id.Value,
            origin = command.Issuer.Origin.ToString(),
            tenant = command.Tenant.Value,
            executionId = command.ExecutionId.Value,
            payloadType = command.Payload.GetType().FullName,
            payload = payloadJson,
        }, Json);
        return "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)));
    }
}

public enum TimerStatus
{
    Set,
    Fired,
    Cancelled,
}

/// <summary>
/// Authoritative condition of one execution. <see cref="Revision"/> is the sequence number of
/// the latest event in this execution's stream, so a command's expected revision and the event
/// order cannot drift apart (ADR-0003). <see cref="Input"/> is what the execution was started
/// with (Domain Model §12.1); it never changes. <see cref="BudgetThresholdReached"/> is set once, when spend
/// crosses the soft threshold.
/// </summary>
public sealed record ExecutionState(
    ExecutionId Id,
    TenantId Tenant,
    string ApplicationName,
    ExecutionPhase Phase,
    long Revision,
    IReadOnlyList<PublishedArtifact> Artifacts,
    IReadOnlyList<ModelCallJournal> ModelCalls,
    IReadOnlyList<StepJournal> Steps,
    string Input,
    bool BudgetThresholdReached = false,
    IReadOnlyList<AgentProfileSelection>? Profiles = null,
    IReadOnlyList<WorkAllocation>? Allocations = null,
    IReadOnlyList<CapabilityCallJournal>? CapabilityCalls = null,
    IReadOnlyList<SpaceDefinition>? Spaces = null,
    IReadOnlyList<Interaction>? Interactions = null,
    IReadOnlyList<QualityVerdict>? Verdicts = null,
    IReadOnlyList<SplitWorkItem>? SplitItems = null,
    IReadOnlyList<GateVerdict>? GateVerdicts = null,
    IReadOnlyList<DurableTimer>? Timers = null,
    IReadOnlyList<DelegationLink>? Delegations = null,
    PackageRef? Package = null,
    IReadOnlyList<ExternalDelegation>? ExternalDelegations = null,
    IReadOnlyList<Question>? Questions = null,
    IReadOnlyList<ApprovalRequest>? Approvals = null,
    OutcomeDeclaration? Outcome = null,
    IReadOnlyList<OutcomeVerdict>? OutcomeVerdicts = null,
    IReadOnlyList<RepairWorkItem>? Repairs = null)
{
    /// <summary>The current version of the outcome's artifact, or null when no outcome was recorded or nothing is published for it.</summary>
    public PublishedArtifact? OutcomeArtifact => Outcome is null ? null : LatestArtifact(Outcome.WorkItemName);

    /// <summary>The latest verdict on the current version of the outcome. A verdict on an older version does not count (ADR-0063, point 5).</summary>
    public OutcomeVerdict? CurrentOutcomeVerdict =>
        OutcomeArtifact is { } artifact
            ? OutcomeVerdicts?.LastOrDefault(verdict => verdict.Artifact.Version == artifact.Version && verdict.Artifact.ContentHash == artifact.ContentHash)
            : null;

    /// <summary>
    /// How the outcome stands (ADR-0063, point 4). An execution that recorded no outcome contract, such as one started before outcomes
    /// were recorded, is NotEvaluated.
    /// </summary>
    public OutcomeAcceptance Acceptance => CurrentOutcomeVerdict?.Outcome switch
    {
        QualityOutcomes.Passed => OutcomeAcceptance.Accepted,
        QualityOutcomes.Failed => OutcomeAcceptance.Rejected,
        QualityOutcomes.Inconclusive => OutcomeAcceptance.Inconclusive,
        _ => OutcomeAcceptance.NotEvaluated,
    };

    /// <summary>The repair this work item was added for, or null when it is not a repair (ADR-0063).</summary>
    public RepairWorkItem? RepairNamed(string workItemName) => Repairs?.FirstOrDefault(repair => repair.WorkItemName == workItemName);

    /// <summary>The admitted repair that has not finished, or null. There is never more than one.</summary>
    public RepairWorkItem? OpenRepair =>
        Repairs?.FirstOrDefault(repair => !Steps.Any(step => step.WorkItemName == repair.WorkItemName && step.Outcome is not null));

    /// <summary>Whether a work item has published what it must: a repair the version after the one it answers, any other item an artifact of its own.</summary>
    public bool HasPublished(string workItemName) =>
        RepairNamed(workItemName) is { } repair
            ? Artifacts.Any(artifact => artifact.WorkItemName == repair.Target && artifact.Version > repair.Answers.Version)
            : Artifacts.Any(artifact => artifact.WorkItemName == workItemName);

    /// <summary>The approval request with this id, or null (ADR-0056).</summary>
    public ApprovalRequest? ApprovalNamed(string id) => (Approvals ?? []).FirstOrDefault(approval => approval.Id == id);

    /// <summary>The question with this id, or null (ADR-0056).</summary>
    public Question? QuestionNamed(string id) => (Questions ?? []).FirstOrDefault(question => question.Id == id);

    /// <summary>The question a work item's tool call asked, or null.</summary>
    public Question? QuestionOf(string workItemName, string callKey) =>
        (Questions ?? []).FirstOrDefault(question => question.WorkItemName == workItemName && question.CallKey == callKey);

    /// <summary>The open external delegation of a work item, or null (ADR-0055).</summary>
    public ExternalDelegation? OpenExternalDelegationOf(string workItemName) =>
        (ExternalDelegations ?? []).FirstOrDefault(delegation => delegation.WorkItemName == workItemName && delegation.IsOpen);

    /// <summary>The position of a work item's open external delegation in <see cref="ExternalDelegations"/>, or -1.</summary>
    public int OpenExternalDelegationIndex(string workItemName)
    {
        var delegations = ExternalDelegations ?? [];
        for (var i = 0; i < delegations.Count; i++)
        {
            if (delegations[i].WorkItemName == workItemName && delegations[i].IsOpen)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The timer with this name, or null when none was set.</summary>
    public DurableTimer? TimerNamed(string name) => Timers?.FirstOrDefault(timer => timer.Name == name);

    /// <summary>The links of a work item's delegation chain, in the order they were proposed (ADR-0051).</summary>
    public IReadOnlyList<DelegationLink> DelegationsOf(string workItemName) =>
        (Delegations ?? []).Where(link => link.WorkItemName == workItemName).ToArray();

    /// <summary>The delegation of a work item that awaits its delegatee's acceptance, or null (ADR-0051).</summary>
    public DelegationLink? PendingDelegationOf(string workItemName) =>
        (Delegations ?? []).FirstOrDefault(link => link.WorkItemName == workItemName && link.Status == DelegationStatus.Proposed);

    /// <summary>The gate verdict on one draft of a work item, or null when none was recorded (ADR-0044).</summary>
    public GateVerdict? GateVerdictOf(string workItemName, int draft) =>
        GateVerdicts?.FirstOrDefault(verdict => verdict.WorkItemName == workItemName && verdict.Draft == draft);

    /// <summary>The criterion results recorded for one draft of a work item, in the order they were recorded.</summary>
    public IReadOnlyList<QualityVerdict> VerdictsOf(string workItemName, int draft) =>
        (Verdicts ?? []).Where(verdict => verdict.WorkItemName == workItemName && verdict.Draft == draft).ToArray();

    /// <summary>The items split off from one work item, in the order they were proposed (ADR-0043).</summary>
    public IReadOnlyList<SplitWorkItem> SplitItemsOf(string parent) =>
        (SplitItems ?? []).Where(item => item.Parent == parent).ToArray();

    /// <summary>A work item's depth: 0 when it was declared, its split record's depth when a split created it (ADR-0043).</summary>
    public int DepthOf(string workItemName) =>
        SplitItems?.FirstOrDefault(item => item.WorkItemName == workItemName)?.Depth ?? 0;

    /// <summary>The verdict recorded for one draft of a work item under one criterion, or null when none was recorded.</summary>
    public QualityVerdict? VerdictOf(string workItemName, int draft, string criterion) =>
        Verdicts?.FirstOrDefault(verdict => verdict.WorkItemName == workItemName && verdict.Draft == draft && verdict.Criterion == criterion);

    /// <summary>The space with this name, or null when none was defined.</summary>
    public SpaceDefinition? SpaceNamed(string name) => Spaces?.FirstOrDefault(space => space.Name == name);

    /// <summary>The interactions addressed to an agent, in the order they were posted (ADR-0042 rule 6).</summary>
    public IReadOnlyList<Interaction> InteractionsTo(string recipient) =>
        (Interactions ?? []).Where(interaction => interaction.Recipient == recipient).ToArray();

    /// <summary>The newest published version of a work item's artifact, or null when it has none.</summary>
    public PublishedArtifact? LatestArtifact(string workItemName) =>
        Artifacts.Where(artifact => artifact.WorkItemName == workItemName).MaxBy(artifact => artifact.Version);

    public WorkAllocation? AllocationOf(string workItemName) => Allocations?.FirstOrDefault(a => a.WorkItemName == workItemName);

    /// <summary>The latest model call of a work item. Each turn of a work item is one call (ADR-0039 amendment).</summary>
    public ModelCallJournal? ModelCallOf(string workItemName) =>
        ModelCalls.Where(c => c.WorkItemName == workItemName).MaxBy(c => c.Turn);

    /// <summary>
    /// Whether turn <paramref name="turn"/> may start: the first turn, the turn after one that has its answer,
    /// or the turn after an open call that already recorded a transport failure (ADR-0048 fallback).
    /// </summary>
    public bool AcceptsTurn(string workItemName, int turn) =>
        ModelCallOf(workItemName) is not { } prior
            ? turn == 1
            : (prior.Content is not null && turn == prior.Turn + 1)
              || (prior.Content is null && prior.FailedAttempts > 0 && turn == prior.Turn + 1);

    /// <summary>
    /// Money already committed toward the budget: settled costs, the current open reservation, and
    /// nothing for earlier open turns abandoned after a transport failure (ADR-0048).
    /// </summary>
    /// <param name="beginning">The work item whose call is about to begin, or null. The failed turn that this call replaces counts as abandoned already.</param>
    /// <param name="turn">The turn that <paramref name="beginning"/> begins.</param>
    public decimal MoneyCommitted(string? beginning = null, int turn = 0)
    {
        var latestTurn = ModelCalls
            .GroupBy(call => call.WorkItemName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(call => call.Turn), StringComparer.Ordinal);
        return ModelCalls.Sum(call =>
        {
            if (call.ActualUsd is { } actual)
            {
                return actual;
            }

            if (call.Content is null
                && call.FailedAttempts > 0
                && latestTurn.TryGetValue(call.WorkItemName, out var latest)
                && call.Turn < (call.WorkItemName == beginning ? Math.Max(latest, turn) : latest))
            {
                return 0m;
            }

            return call.ReservedUsd ?? 0m;
        }) + (ExternalDelegations ?? []).Sum(delegation => delegation.ReservedUsd);
    }

    /// <summary>
    /// What the dearest answered call of one principal in this execution counts for, or 0 without any (ADR-0069). One without a reported cost
    /// counts at its reservation. With <paramref name="offering"/>, only calls to that offering are compared.
    /// </summary>
    public decimal DearestModelCall(PrincipalId caller, string? offering = null) =>
        ModelCalls
            .Where(call => call.Content is not null && call.RequestedBy == caller && (offering is null || call.OfferingId == offering))
            .Select(call => call.ActualUsd ?? call.ReservedUsd ?? 0m)
            .DefaultIfEmpty(0m)
            .Max();

    /// <summary>
    /// Model spend already charged to one agent on one work item, as of admitting <paramref name="nextTurn"/>.
    /// A failed turn being replaced releases its reservation on commit. Unknown legacy cost or attribution
    /// is not treated as free.
    /// </summary>
    public decimal? AssignmentMoneyCommitted(string workItemName, PrincipalId agent, int nextTurn) =>
        AssignmentSpend(workItemName, agent, nextTurn)?.Committed;

    /// <summary>
    /// What <see cref="AssignmentMoneyCommitted"/> counts, with the dearest of those calls. A call without a known cost
    /// counts at its reservation in both.
    /// </summary>
    public (decimal Committed, decimal Dearest)? AssignmentSpend(string workItemName, PrincipalId agent, int nextTurn)
    {
        decimal total = 0;
        decimal dearest = 0;
        foreach (var call in ModelCalls)
        {
            if (call.WorkItemName != workItemName || (call.RequestedBy is { } caller && caller != agent))
            {
                continue;
            }

            if (call.ActualUsd is null && call.Content is null && call.FailedAttempts > 0 && call.Turn < nextTurn)
            {
                continue;
            }

            var cost = call.ActualUsd ?? call.ReservedUsd;
            if (cost is null or < 0 || (call.RequestedBy is null && cost != 0))
            {
                return null;
            }

            if (cost.Value > decimal.MaxValue - total)
            {
                return null;
            }

            total += cost.Value;
            dearest = Math.Max(dearest, cost.Value);
        }

        return (total, dearest);
    }

    /// <summary>
    /// Tokens already committed toward the budget: settled usage, the current open reservation, and
    /// nothing for earlier open turns abandoned after a transport failure (ADR-0007, ADR-0048).
    /// A settled call with no reported usage keeps its whole reservation.
    /// </summary>
    public long TokensCommitted()
    {
        var latestTurn = ModelCalls
            .GroupBy(call => call.WorkItemName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(call => call.Turn), StringComparer.Ordinal);
        long total = 0;
        foreach (var call in ModelCalls)
        {
            if (call.ActualTokens is { } actual)
            {
                total += actual;
                continue;
            }

            if (call.Content is null
                && call.FailedAttempts > 0
                && latestTurn.TryGetValue(call.WorkItemName, out var latest)
                && call.Turn < latest)
            {
                continue;
            }

            // An answered call with no usage, and an open call, keep the reservation.
            total += call.ReservedTokens ?? 0;
        }

        return total;
    }

    public CapabilityCallJournal? CapabilityCallOf(string workItemName, string idempotencyKey) =>
        CapabilityCalls?.FirstOrDefault(c => c.WorkItemName == workItemName && c.IdempotencyKey == idempotencyKey);

    /// <summary>The profile <paramref name="agent"/> was switched to, or null for its default.</summary>
    public string? ProfileOf(string agent) => Profiles?.FirstOrDefault(p => p.Agent == agent)?.Profile;
}

/// <summary>The offering chosen for a work item, under the profile its agent had then.</summary>
public sealed record WorkAllocation(string WorkItemName, string? Profile, string OfferingId);

/// <summary>An agent's profile for the rest of one execution.</summary>
public sealed record AgentProfileSelection(string Agent, string Profile);

/// <summary>
/// Completed, Failed and Cancelled are terminal (Domain Model §12.1): no later command changes
/// the phase, the journals or the artifacts.
/// </summary>
public enum ExecutionPhase
{
    Running,
    Cancelled,
    Completed,
    Failed,
}

public static class ExecutionPhases
{
    public static bool IsTerminal(this ExecutionPhase phase) => phase != ExecutionPhase.Running;
}
