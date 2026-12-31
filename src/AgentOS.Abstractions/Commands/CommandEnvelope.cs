using System.Text.Json.Serialization;

namespace AgentOS.Abstractions;

/// <summary>Who issued a command. All four origins go through the same admission pipeline (ADR-0004).</summary>
public enum CommandOrigin
{
    Application,
    Agent,
    Human,
    System,
}

/// <summary>The principal a command claims to be. Authority is checked later, against grants.</summary>
public sealed record Principal(PrincipalId Id, CommandOrigin Origin);

/// <summary>Identity of the object a command or event is about. References cross aggregates by id only (ADR-0002).</summary>
public sealed record SubjectRef(string Kind, string Id);

public static class SubjectKinds
{
    public const string Execution = "execution";
}

public static class CommandTypes
{
    public const string StartExecution = "StartExecution";
    public const string CancelExecution = "CancelExecution";
    public const string PublishArtifact = "PublishArtifact";
    public const string BeginModelCall = "BeginModelCall";
    public const string CompleteModelCall = "CompleteModelCall";
    public const string RecordModelCallFailure = "RecordModelCallFailure";
    public const string BeginStep = "BeginStep";
    public const string CompleteStep = "CompleteStep";
    public const string CompleteExecution = "CompleteExecution";
    public const string FailExecution = "FailExecution";
    public const string RecordBudgetThreshold = "RecordBudgetThreshold";
    public const string SwitchAgentProfile = "SwitchAgentProfile";
    public const string Allocate = "Allocate";
    public const string InvokeCapability = "InvokeCapability";
    public const string BeginCapabilityInvocation = "BeginCapabilityInvocation";
    public const string CompleteCapabilityInvocation = "CompleteCapabilityInvocation";
    public const string DefineSpace = "DefineSpace";
    public const string PostInteraction = "PostInteraction";
    public const string RecordQualityVerdict = "RecordQualityVerdict";
    public const string RecordGateVerdict = "RecordGateVerdict";
    public const string RecordOutcomeVerdict = "RecordOutcomeVerdict";
    public const string RecordArtifactIntegrityFailure = "RecordArtifactIntegrityFailure";
    public const string ProposeSplit = "ProposeSplit";
    public const string ProposeRepair = "ProposeRepair";
    public const string Delegate = "Delegate";
    public const string AcceptDelegation = "AcceptDelegation";
    public const string DelegateExternal = "DelegateExternal";
    public const string RecordExternalDelegation = "RecordExternalDelegation";
    public const string RecordToolAnswer = "RecordToolAnswer";
    public const string AskQuestion = "AskQuestion";
    public const string AnswerQuestion = "AnswerQuestion";
    public const string DecideApproval = "DecideApproval";
    public const string RunCommand = "RunCommand";
    public const string BeginCommandRun = "BeginCommandRun";
    public const string CompleteCommandRun = "CompleteCommandRun";
    public const string SetTimer = "SetTimer";
    public const string CancelTimer = "CancelTimer";
    public const string FireTimer = "FireTimer";
}

public static class EventTypes
{
    public const string ExecutionStarted = "Execution.Started";
    public const string ExecutionCancelled = "Execution.Cancelled";
    public const string ExecutionCompleted = "Execution.Completed";
    public const string ExecutionFailed = "Execution.Failed";
    public const string ArtifactPublished = "Artifact.Published";
    public const string ModelCallIntentRecorded = "ModelCall.IntentRecorded";
    public const string ModelCallCompleted = "ModelCall.Completed";
    public const string ModelCallFailed = "ModelCall.Failed";
    public const string StepStarted = "Step.Started";
    public const string StepCompleted = "Step.Completed";
    public const string CommandRejected = "CommandRejected";
    public const string BudgetThresholdReached = "Budget.ThresholdReached";
    public const string AgentProfileSwitched = "Agent.ProfileSwitched";
    public const string AllocationMade = "Allocation.Made";
    public const string AllocationInfeasible = "Allocation.Infeasible";
    public const string CapabilityInvocationRecorded = "Capability.InvocationRecorded";
    public const string CapabilityInvocationStarted = "Capability.InvocationStarted";
    public const string CapabilityInvocationCompleted = "Capability.InvocationCompleted";
    public const string SpaceDefined = "Space.Defined";
    public const string SpaceInteractionPosted = "Space.InteractionPosted";
    public const string QualityVerdictRecorded = "Quality.VerdictRecorded";
    public const string GateDecided = "Quality.GateDecided";
    public const string OutcomeDecided = "Quality.OutcomeDecided";
    public const string ArtifactIntegrityFailed = "Artifact.IntegrityFailed";
    public const string WorkItemSplit = "WorkItem.Split";
    public const string WorkItemRepair = "WorkItem.Repair";
    public const string DelegationProposed = "Delegation.Proposed";
    public const string ExternalDelegationRequested = "ExternalDelegation.Requested";
    public const string ExternalDelegationUpdated = "ExternalDelegation.Updated";
    public const string DelegationAccepted = "Delegation.Accepted";
    public const string ToolAnswerRecorded = "Tool.AnswerRecorded";
    public const string QuestionAsked = "Question.Asked";
    public const string QuestionAnswered = "Question.Answered";
    public const string ApprovalRequested = "Approval.Requested";
    public const string ApprovalDecided = "Approval.Decided";
    public const string CommandRunRequested = "Command.RunRequested";
    public const string CommandRunStarted = "Command.RunStarted";
    public const string CommandRunCompleted = "Command.RunCompleted";
    public const string TimerSet = "Timer.Set";
    public const string TimerCancelled = "Timer.Cancelled";
    public const string TimerFired = "Timer.Fired";
}

public abstract record CommandPayload;

/// <summary>
/// Opens an execution of a named application. The application body is not interpreted here.
/// <see cref="Input"/> is stored with the execution, so every later run uses the same one.
/// <see cref="Package"/> names the checked package the host runs it from, or is null when the host compiled source (ADR-0045).
/// <see cref="Outcome"/> is the outcome the execution must produce, or null when the host names none (ADR-0063).
/// </summary>
public sealed record StartExecutionPayload(
    string ApplicationName, string Input = "", PackageRef? Package = null, OutcomeDeclaration? Outcome = null) : CommandPayload;

/// <summary>
/// The outcome of an execution's objective (ADR-0063, point 5): its name, the work item whose artifact it is, and the contract that
/// artifact must pass, or null. It is recorded when the execution starts and never changes, so a later deployment cannot drop the check.
/// <see cref="MaxRepairs"/> is how many times a rejected outcome may be repaired: the <c>revise max N</c> of that contract, or 0 (point 13).
/// </summary>
public sealed record OutcomeDeclaration(string Name, string WorkItemName, string? Contract = null, int MaxRepairs = 0);

/// <summary>
/// The package an execution runs from (ADR-0045): its identity, the SHA-256 of its lock written <c>sha256:</c> and 64
/// lowercase hex digits, and the version its manifest names. Recorded when the execution starts; a host running another
/// package does not resume it.
/// </summary>
public sealed record PackageRef(string Identity, string Version);

public sealed record CancelExecutionPayload(string Reason) : CommandPayload;

/// <summary>
/// Publishes the output of one work item. The offering id is the pinned model that produced
/// <see cref="Content"/>; admission records it and does not call the model itself.
/// </summary>
/// <param name="Format">
/// <see cref="ArtifactFormats.Json"/> when the content was checked against its declared type and is written as JSON (ADR-0065), else null.
/// Left out of the stored command when null, so a command parked before this existed keeps its hash.
/// </param>
public sealed record PublishArtifactPayload(
    string WorkItemName, string ArtifactType, string OfferingId, string Content, int Version = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Format = null) : CommandPayload;

/// <summary>How an artifact's content is written, when it is more than text (ADR-0065, point 8).</summary>
public static class ArtifactFormats
{
    /// <summary>JSON that fits the artifact's declared type.</summary>
    public const string Json = "json";
}

/// <summary>
/// Records that a model call is about to be sent. The call itself happens only after this commits (ADR-0014).
/// <see cref="ReserveUsd"/> is the most the call may cost, reserved before it is sent. Null means the call names no reservation.
/// <see cref="ReserveTokens"/> is the worst-case token use, reserved before the call is sent. Null means the call names no token reservation.
/// </summary>
/// <param name="FallbackFrom">
/// When this call is the next offering after a transport failure, the offering that failed (ADR-0048).
/// </param>
/// <param name="FallbackReason">Why the chain moved, when <see cref="FallbackFrom"/> is set.</param>
public sealed record BeginModelCallPayload(
    string WorkItemName, string OfferingId, string IdempotencyKey, decimal? ReserveUsd = null, int Turn = 1,
    IReadOnlyList<ArtifactReference>? Inputs = null, IReadOnlyList<InteractionReference>? Reads = null,
    string? FallbackFrom = null, string? FallbackReason = null, long? ReserveTokens = null) : CommandPayload;

/// <summary>A reference to one artifact version a model call reads (ADR-0041). The hash must match the published version.</summary>
public sealed record ArtifactReference(string WorkItemName, int Version, string ContentHash);

/// <summary>One interaction a model call read: its space and its sequence number within that space (ADR-0042).</summary>
public sealed record InteractionReference(string Space, int Sequence);

/// <summary>
/// Records that an attempt at a journaled model call failed, so the count of failed attempts
/// survives restarts and a call that keeps failing can end the execution instead of being
/// retried forever. <see cref="Attempt"/> is the attempt that failed, counted from 1; it keeps
/// a re-sent record of the same attempt from counting twice.
/// </summary>
public sealed record RecordModelCallFailurePayload(string WorkItemName, string OfferingId, int Attempt, string Reason) : CommandPayload;

/// <summary>
/// Records the model response for a call whose intent is already journaled. Recovery reuses this instead of calling again.
/// <see cref="ActualUsd"/> is what the call actually cost, which replaces its reservation. Null when the provider reports no cost:
/// the reservation then stands as the spend, which is conservative.
/// <see cref="ActualTokens"/> is the tokens the provider reported. Null keeps the whole token reservation.
/// </summary>
public sealed record CompleteModelCallPayload(
    string WorkItemName, string OfferingId, string Content, decimal? ActualUsd = null, IReadOnlyList<ModelToolRequest>? ToolRequests = null,
    long? ActualTokens = null) : CommandPayload;

/// <summary>A tool the model asked for in one turn (ADR-0039 amendment). <see cref="ArgumentsJson"/> is the model's own text.</summary>
public sealed record ModelToolRequest(string Id, string Name, string ArgumentsJson);

/// <summary>
/// Records the intent to call a capability (a tool) for one work item, before the Tool Gateway sends anything (ADR-0039).
/// <see cref="IdempotencyKey"/> identifies the call within the work item, so a re-sent intent cannot be journaled twice.
/// <see cref="ArgumentsJson"/> is what the tool will be sent, as <see cref="ToolArguments"/> writes it, so a person approves exactly that
/// (ADR-0064, point 2). A call asked for before arguments were kept has none, and its stored text and its hash stay as they were.
/// </summary>
public sealed record InvokeCapabilityPayload(
    string WorkItemName, string Capability, string EffectClass, string IdempotencyKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArgumentsJson = null) : CommandPayload;

/// <summary>
/// The runtime is about to send an admitted call (ADR-0064, point 3). It is accepted once for each call, in its own commit, so only one host
/// sends it, and a call that was never sent can be told from one that may have been.
/// </summary>
public sealed record BeginCapabilityInvocationPayload(string WorkItemName, string IdempotencyKey) : CommandPayload;

/// <summary>Records what the tool answered for a journaled capability call. Recovery reuses this and never sends the call again.</summary>
public sealed record CompleteCapabilityInvocationPayload(string WorkItemName, string Capability, string IdempotencyKey, int Status, string Body) : CommandPayload;

/// <summary>Opens a directed collaboration space for the execution (ADR-0042). Its members are the agents that may post in it.</summary>
public sealed record DefineSpacePayload(string SpaceName, string Pattern, IReadOnlyList<string> Members) : CommandPayload;

/// <summary>
/// Posts one interaction in a space (ADR-0042). <see cref="Sender"/> must be the issuing agent, and the sender's autonomy must
/// allow <c>message &lt;Recipient&gt;</c>. <see cref="Artifact"/> optionally refers to a published artifact version (ADR-0041).
/// </summary>
public sealed record PostInteractionPayload(string SpaceName, string Sender, string Recipient, string Kind, string Content, ArtifactReference? Artifact = null) : CommandPayload;

/// <summary>The outcomes of a criterion or a gate (ADR-0031).</summary>
public static class QualityOutcomes
{
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string Inconclusive = "Inconclusive";

    public static bool IsKnown(string? outcome) => outcome is Passed or Failed or Inconclusive;
}

/// <summary>
/// One criterion's result on one draft (ADR-0031, ADR-0044): its outcome, whether the criterion is mandatory, the score and the
/// evaluator's confidence when there are any, a rationale, and evidence. The quality engine records it.
/// </summary>
public sealed record RecordQualityVerdictPayload(
    string WorkItemName, int Draft, string Criterion, string Outcome, bool Mandatory,
    decimal? Score, decimal? Confidence, string? Rationale, IReadOnlyList<string> Evidence) : CommandPayload;

/// <summary>A gate's verdict on one draft (ADR-0044): its contract's outcome, and the mandatory criteria that did not pass.</summary>
public sealed record RecordGateVerdictPayload(string WorkItemName, int Draft, string Contract, string Outcome, IReadOnlyList<string> NotPassed) : CommandPayload;

/// <summary>
/// The verdict of the outcome's contract on one version of the outcome's artifact (ADR-0063, point 6): <see cref="Outcome"/> is one of
/// <see cref="QualityOutcomes"/>, and <see cref="NotPassed"/> names the mandatory criteria that did not pass. The quality engine records it,
/// with the result of every criterion it rests on, so a verdict is never recorded without its evidence.
/// A Passed or Failed verdict is final for its version. An Inconclusive one may be followed by another.
/// </summary>
public sealed record RecordOutcomeVerdictPayload(
    ArtifactReference Artifact, string Contract, string Outcome, IReadOnlyList<string> NotPassed,
    IReadOnlyList<OutcomeCriterionResult> Results) : CommandPayload;

/// <summary>
/// One criterion's result on a version of the outcome (ADR-0063, point 7). <see cref="Operator"/> and <see cref="Threshold"/> are the
/// rule the score was compared with, and are null when the criterion could not run.
/// </summary>
public sealed record OutcomeCriterionResult(
    string Criterion, string Outcome, bool Mandatory, decimal? Score, string? Operator, decimal? Threshold,
    decimal? Confidence, string? Rationale, IReadOnlyList<string> Evidence);

/// <summary>The kinds of repair. There is one: the work item that produced the outcome is revised (ADR-0063, point 13).</summary>
public static class RepairKinds
{
    public const string Revise = "revise";
}

/// <summary>
/// The least a repair needs from the budget: its model calls, with the judge's, and their cost and tokens at worst. A cost or a token
/// count is null when it is not known, which an application with that limit refuses.
/// </summary>
public sealed record RepairNeed(int ModelCalls, decimal? Usd = null, long? Tokens = null);

/// <summary>
/// Asks for one repair of a rejected outcome (ADR-0063, points 10 to 13). <see cref="Answers"/> is the version whose Failed verdict it
/// answers, <see cref="Criteria"/> are all the criteria that failed on it, and <see cref="Target"/> is the work item to revise. Admission
/// adds one work item for it, checks <see cref="Need"/> against what the budget has left, and lets only the runtime ask. Nothing is
/// reserved: each model call of the repair is checked again when it is made.
/// </summary>
public sealed record ProposeRepairPayload(
    ArtifactReference Answers, IReadOnlyList<string> Criteria, string Kind, string Target, RepairNeed Need) : CommandPayload;

/// <summary>How the outcome of an execution stands (ADR-0063, point 4). It is separate from how the execution ended.</summary>
public enum OutcomeAcceptance
{
    /// <summary>There is no outcome contract, or the current version of the outcome has not been judged.</summary>
    NotEvaluated,

    /// <summary>Every mandatory criterion passed on the current version.</summary>
    Accepted,

    /// <summary>A mandatory criterion failed on the current version.</summary>
    Rejected,

    /// <summary>The current version could not be judged.</summary>
    Inconclusive,
}

/// <summary>
/// Records that a read found a stored version whose content no longer hashes to its reference (ADR-0041). The kernel
/// checks the claim against what it stores: <see cref="ObservedHash"/> must be the hash of the stored content, and it must
/// differ from <see cref="ExpectedHash"/>, the hash the version carries.
/// </summary>
public sealed record RecordArtifactIntegrityFailurePayload(string WorkItemName, int Version, string ExpectedHash, string ObservedHash) : CommandPayload;

/// <summary>One item of a proposed split (ADR-0043): its name under the parent, its part of the work, and the siblings it waits for.</summary>
public sealed record SplitItemProposal(string Name, string Instruction, IReadOnlyList<string>? After = null);

/// <summary>
/// Proposes splitting an open work item into dependent items (ADR-0043). Only the agent working on the parent may propose it.
/// <see cref="CallKey"/> names the tool call that proposed it, when a model did.
/// </summary>
public sealed record ProposeSplitPayload(string ParentWorkItem, IReadOnlyList<SplitItemProposal> Items, string? CallKey = null) : CommandPayload;

/// <summary>
/// An agent hands its open work item to another agent in a collaboration space they both belong to (ADR-0051, rules 1 and 2).
/// <see cref="Handoff"/> names artifacts of the execution only. The chain so far is read from the journal, not sent by the caller.
/// </summary>
public sealed record DelegatePayload(string WorkItemName, string Delegatee, IReadOnlyList<ArtifactReference>? Handoff = null) : CommandPayload;

/// <summary>
/// An agent hands its open work item to an external agent the deployment declared (ADR-0055). Admitted under
/// <c>coordination.delegate</c>. <see cref="ObservedCardHash"/> is the hash of the Agent Card the runtime read just before;
/// admission refuses it when it differs from the hash recorded at deployment. The price comes from the deployment, never
/// from the caller.
/// </summary>
public sealed record DelegateExternalPayload(string WorkItemName, string Agent, string ObservedCardHash) : CommandPayload;

/// <summary>
/// The host records how a work item's open external delegation has moved on (ADR-0055, point 5): <see cref="Status"/> is one of
/// Sending, Running, Completed, Failed or Held; <see cref="TaskId"/> is the external agent's task once known, and never changes;
/// <see cref="TaskState"/> is the state the agent last reported; <see cref="Reason"/> says why a delegation failed or is held.
/// Only the host records it, never an agent.
/// </summary>
public sealed record RecordExternalDelegationPayload(
    string WorkItemName, string Status, string? TaskId = null, string? TaskState = null, string? Reason = null) : CommandPayload;

/// <summary>The named delegatee takes over a proposed delegation (ADR-0051, rule 5).</summary>
public sealed record AcceptDelegationPayload(string WorkItemName) : CommandPayload;

/// <summary>
/// Records the answer to a built-in tool whose effect is itself an admitted command, such as <c>split</c> (ADR-0043). The runtime
/// issues it, so the answer is journaled with the turn like any tool answer, without a capability invocation.
/// </summary>
public sealed record RecordToolAnswerPayload(string WorkItemName, string Tool, string CallKey, int Status, string Body) : CommandPayload;

/// <summary>
/// An agent asks a person a question from its tool call <see cref="CallKey"/> (ADR-0056, decisions 8 and 9). It is admitted under
/// <c>human.ask</c>. The role that may answer comes from the agent's rule, never from the payload, so a model cannot choose who answers.
/// </summary>
public sealed record AskQuestionPayload(string WorkItemName, string CallKey, string Question, IReadOnlyList<string>? Choices = null) : CommandPayload;

/// <summary>A person answers an open question (ADR-0056, decision 10). It is admitted under <c>human.answer</c>; only the first answer counts.</summary>
public sealed record AnswerQuestionPayload(string QuestionId, string Answer) : CommandPayload;

/// <summary>
/// A person decides a parked approval request (ADR-0056, decision 3): approves or refuses it with an optional reason.
/// It is admitted under <c>approval.decide</c>; only a person holding the role the request names may decide.
/// </summary>
public sealed record DecideApprovalPayload(string ApprovalId, bool Approved, string? Reason = null) : CommandPayload;

/// <summary>
/// An agent requests to run a declared command in a declared workspace (ADR-0058, decisions 4 and 5).
/// It is admitted under <c>command.run</c>; admission refuses undeclared commands, agents without an allow rule,
/// and parameters that do not match their declared types or patterns before anything runs.
/// </summary>
public sealed record RunCommandPayload(
    string WorkItemName,
    string CommandName,
    IReadOnlyDictionary<string, string>? Parameters = null,
    string? CallKey = null) : CommandPayload;

/// <summary>
/// The runtime is about to start an admitted command (ADR-0058, decision 5). A request alone does not say this: a person may approve
/// a parked command while no run is there to start it. A command that started and has no result was cut off, and is never run again.
/// </summary>
public sealed record BeginCommandRunPayload(string WorkItemName, string CallKey) : CommandPayload;

/// <summary>How a command that started came to its end (ADR-0058, decisions 5 and 6).</summary>
public static class CommandRunOutcomes
{
    /// <summary>The program ended by itself, with an exit code.</summary>
    public const string Exited = "exited";

    /// <summary>It passed its time limit and was killed.</summary>
    public const string Stopped = "stopped";

    /// <summary>It passed its memory limit and was killed.</summary>
    public const string OutOfMemory = "out-of-memory";

    /// <summary>The runtime stopped while it ran, so how it ended is not known. It is not run again.</summary>
    public const string Interrupted = "interrupted";

    /// <summary>The sandbox could not run it.</summary>
    public const string Failed = "failed";

    public static bool IsKnown(string? outcome) => outcome is Exited or Stopped or OutOfMemory or Interrupted or Failed;
}

/// <summary>The runtime records how a started command ended: its exit code when it had one, how long it ran, and its cut output.</summary>
public sealed record CompleteCommandRunPayload(
    string WorkItemName, string CallKey, string Outcome, int? ExitCode, long DurationMs, string Output) : CommandPayload;

/// <summary>Opens the one step for a work item. A later begin of the same item is rejected; recovery continues this step.</summary>
/// <summary>Begins a step. <see cref="Inputs"/> are the versions the step pins for its whole run (ADR-0041 decision 4).</summary>
/// <param name="WithApplicationInput">
/// True when the step reads the application's input beside the versions it pins. A step that pins nothing reads only that input.
/// </param>
/// <param name="ChecksResult">
/// True when the step's answer is checked against its declared type before it is published (ADR-0065). A step that began before this
/// was recorded is finished without the check.
/// </param>
public sealed record BeginStepPayload(
    string WorkItemName, int StepNumber, IReadOnlyList<ArtifactReference>? Inputs = null, string? Agent = null, bool WithApplicationInput = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ChecksResult = false) : CommandPayload;

/// <summary>Closes an open step after its artifact has been published. A repair's artifact is the next version of its target's (ADR-0063).</summary>
public sealed record CompleteStepPayload(string WorkItemName) : CommandPayload;

/// <summary>
/// Ends a running execution whose work is done. Admission refuses it while a step or model call is open, while the execution's outcome
/// has not been published, and until the outcome's contract has passed on its current version (ADR-0063, point 5).
/// </summary>
public sealed record CompleteExecutionPayload : CommandPayload;

/// <summary>
/// Ends a running execution that cannot finish, for example because governance rejected one of
/// its work items (Domain Model §12.1, Active → Failed). Open steps stay open in the journal.
/// </summary>
public sealed record FailExecutionPayload(string Reason) : CommandPayload;

/// <summary>What firing a timer does (ADR-0050). Each purpose has one transition in the kernel.</summary>
public static class TimerPurposes
{
    /// <summary>Firing fails the execution, in the same commit.</summary>
    public const string Deadline = "deadline";

    /// <summary>Firing records <see cref="EventTypes.TimerFired"/> and changes nothing else; whoever waits for it continues.</summary>
    public const string Wake = "wake";

    /// <summary>Firing supplies a timeout result to the waiting tool. Only asking a question sets this timer.</summary>
    public const string QuestionExpiry = "question-expiry";

    /// <summary>Firing refuses the parked command. Only parking an approval sets this timer.</summary>
    public const string ApprovalExpiry = "approval-expiry";

    public static bool IsKnown(string? purpose) => purpose is Deadline or Wake or QuestionExpiry or ApprovalExpiry;
}

/// <summary>Sets a durable timer on a running execution (ADR-0014 rule 6). A name is used once per execution.</summary>
public sealed record SetTimerPayload(string TimerName, string Purpose, DateTimeOffset DueAt) : CommandPayload;

/// <summary>Cancels a timer that has not fired. It then never fires.</summary>
public sealed record CancelTimerPayload(string TimerName) : CommandPayload;

/// <summary>Fires a due timer. It may be sent more than once, by more than one host; the timer fires once.</summary>
public sealed record FireTimerPayload(string TimerName) : CommandPayload;

/// <summary>
/// Records that spend crossed the application's soft budget threshold. Admission checks the claim against
/// its own journal, and records it at most once per execution.
/// </summary>
public sealed record RecordBudgetThresholdPayload : CommandPayload;

/// <summary>Changes the profile an agent uses for work it has not started yet.</summary>
public sealed record SwitchAgentProfilePayload(string AgentName, string Profile) : CommandPayload;

/// <summary>
/// Records the model chosen for a work item, or with a null <see cref="OfferingId"/> that none is feasible.
/// <see cref="Explanation"/> is the JSON record of candidates, exclusions and the evaluator plan (ADR-0026).
/// </summary>
public sealed record AllocatePayload(string WorkItemName, string AgentName, string? Profile, string? OfferingId, string Explanation) : CommandPayload;

/// <summary>
/// A request to change authoritative state (Domain Model §12.4). Carrying one of these does not
/// mean it happened; the kernel admission pipeline decides that.
/// </summary>
public sealed record CommandEnvelope(
    CommandId Id,
    string IdempotencyKey,
    string Type,
    int TypeVersion,
    SubjectRef Target,
    long? ExpectedRevision,
    Principal Issuer,
    TenantId Tenant,
    ExecutionId ExecutionId,
    CorrelationId CorrelationId,
    string? CausationId,
    CommandPayload Payload);
