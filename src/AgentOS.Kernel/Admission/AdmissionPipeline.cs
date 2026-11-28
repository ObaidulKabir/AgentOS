using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Admission;

/// <summary>
/// The only way to change execution state (ADR-0004). Stages 1–5 and apply are enforced.
/// Autonomy, policy and budget record a deferred pass so the stage list stays the real one;
/// they start rejecting in M2. Approval routing is a no-op until a stage asks for approval.
/// Admission never calls a model or another service.
/// </summary>
public sealed class AdmissionPipeline
{
    public const int MaxIdempotencyKeyLength = 256;
    public const int MaxNameLength = 256;
    public const int MaxReasonLength = 1024;
    public const int MaxPayloadChars = 65_536;
    public const int SupportedTypeVersion = 1;

    private readonly IExecutionStore _store;
    private readonly AdmissionCatalog _catalog;
    private readonly TimeProvider _clock;
    private readonly IEventIdGenerator _ids;

    public AdmissionPipeline(IExecutionStore store, AdmissionCatalog catalog, TimeProvider? clock = null, IEventIdGenerator? ids = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _clock = clock ?? TimeProvider.System;
        _ids = ids ?? new GuidEventIdGenerator();
    }

    public AdmissionResult Submit(CommandEnvelope command)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var activity = Telemetry.ActivitySource.StartActivity("kernel.admission");
        activity?.SetTag("command.type", command.Type);
        activity?.SetTag("tenant", command.Tenant.Value);

        // Captured once. A lease loss after this point fails the commit closed.
        var epoch = _store.Epoch;
        var trace = new List<StageTrace>();

        var earlier = Earlier(command);
        if (earlier is not null)
        {
            return earlier;
        }

        if (!TryCheckEnvelope(command, out var problem))
        {
            return Reject(epoch, command, AdmissionStage.Envelope, problem.Rule, "invalid", problem.Message, trace, appendToExecution: false);
        }

        trace.Add(new StageTrace(AdmissionStage.Envelope, "envelope-valid", StageOutcome.Passed));
        trace.Add(new StageTrace(AdmissionStage.Deduplication, "first-delivery", StageOutcome.Passed));

        if (command.Issuer is null || !_catalog.IsKnown(command.Issuer.Id))
        {
            return Reject(epoch, command, AdmissionStage.Authentication, "issuer-unknown", "unauthenticated", "Issuer is not a known principal.", trace, appendToExecution: false);
        }

        trace.Add(new StageTrace(AdmissionStage.Authentication, "issuer-known", StageOutcome.Passed));

        // Permission uses the catalog only. It must not read the execution, so a missing grant
        // looks the same whether or not the target exists (ADR-0004: permission before state).
        var action = ActionFor(command.Type);
        if (!_catalog.HasGrant(command.Tenant, command.Issuer.Id, action))
        {
            return Reject(epoch, command, AdmissionStage.Permission, "no-grant", "forbidden", "Issuer has no grant for this action in this tenant.", trace, appendToExecution: false);
        }

        trace.Add(new StageTrace(AdmissionStage.Permission, "grant-matched", StageOutcome.Passed));

        if (!TryCheckState(command, out var stateProblem))
        {
            return Reject(epoch, command, AdmissionStage.StateValidity, stateProblem.Rule, "conflict", stateProblem.Message, trace, appendToExecution: true);
        }

        trace.Add(new StageTrace(AdmissionStage.StateValidity, "state-allows", StageOutcome.Passed));

        if (command.Issuer.Origin == CommandOrigin.Agent)
        {
            var decision = _catalog.AutonomyFor(command.Issuer.Id, AutonomyKey(command.Type));
            if (decision != AutonomyDecision.Allow)
            {
                var (rule, message) = decision switch
                {
                    AutonomyDecision.Deny => ("autonomy-deny", "The agent's autonomy denies this action."),
                    AutonomyDecision.RequireApproval => ("require-approval", "This action requires approval, which is not routed yet."),
                    _ => ("default-deny", "The agent has no allow rule for this action."),
                };
                return Reject(epoch, command, AdmissionStage.Autonomy, rule, "autonomy", message, trace, appendToExecution: true);
            }

            trace.Add(new StageTrace(AdmissionStage.Autonomy, "autonomy-allows", StageOutcome.Passed));
        }
        else
        {
            trace.Add(new StageTrace(AdmissionStage.Autonomy, "not-agent-origin", StageOutcome.Passed));
        }

        var policy = _catalog.PolicyFor(AutonomyKey(command.Type));
        if (policy != PolicyDecision.Allow)
        {
            var (rule, message) = policy == PolicyDecision.Deny
                ? ("policy-deny", "Policy denies this action.")
                : ("require-approval", "Policy requires approval, which is not routed yet.");
            return Reject(epoch, command, AdmissionStage.Policy, rule, "policy", message, trace, appendToExecution: true);
        }

        trace.Add(new StageTrace(AdmissionStage.Policy, "policy-allows", StageOutcome.Passed));
        if (command.Type == CommandTypes.BeginModelCall)
        {
            var recorded = _store.FindExecution(command.ExecutionId)?.ModelCalls.Count ?? 0;
            switch (_catalog.ReserveModelCall(recorded))
            {
                case ModelCallBudgetDecision.Unevaluable:
                    return Reject(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "budget-unevaluable",
                        "budget",
                        "The model-call budget cannot be evaluated yet.",
                        trace,
                        appendToExecution: true);
                case ModelCallBudgetDecision.Exhausted:
                    return Reject(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "budget-exhausted",
                        "budget",
                        "The model-call budget is exhausted.",
                        trace,
                        appendToExecution: true);
                case ModelCallBudgetDecision.Reserve:
                    trace.Add(new StageTrace(AdmissionStage.Budget, "budget-reserved", StageOutcome.Passed));
                    break;
                default:
                    trace.Add(new StageTrace(AdmissionStage.Budget, "no-model-call-limit", StageOutcome.Passed));
                    break;
            }
        }
        else
        {
            trace.Add(new StageTrace(AdmissionStage.Budget, "no-reservation", StageOutcome.Passed));
        }

        trace.Add(new StageTrace(AdmissionStage.ApprovalRouting, "no-approval-required", StageOutcome.Passed));

        return Apply(epoch, command, trace);
    }

    private AdmissionResult Apply(long epoch, CommandEnvelope command, List<StageTrace> trace)
    {
        var record = Remember(command, accepted: true, AdmissionStage.Apply, "applied", rejectionCode: null, "Admitted.");
        CommitRequest request = command.Payload switch
        {
            StartExecutionPayload start => new CreateExecutionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ExecutionStarted, JsonSerializer.Serialize(new { applicationName = start.ApplicationName })),
                start.ApplicationName),
            CancelExecutionPayload cancel => new ApplyTransitionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ExecutionCancelled, JsonSerializer.Serialize(new { reason = cancel.Reason })),
                ExecutionPhase.Cancelled,
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision.")),
            BeginModelCallPayload begin => new BeginModelCallCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ModelCallIntentRecorded, JsonSerializer.Serialize(new
                {
                    workItemName = begin.WorkItemName,
                    offeringId = begin.OfferingId,
                    idempotencyKey = begin.IdempotencyKey,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new ModelCallJournal(begin.WorkItemName, begin.OfferingId, begin.IdempotencyKey, Content: null)),
            CompleteModelCallPayload done => new CompleteModelCallCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ModelCallCompleted, JsonSerializer.Serialize(new
                {
                    workItemName = done.WorkItemName,
                    offeringId = done.OfferingId,
                    content = done.Content,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                done.WorkItemName,
                done.OfferingId,
                done.Content),
            BeginStepPayload step => new BeginStepCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.StepStarted, JsonSerializer.Serialize(new
                {
                    workItemName = step.WorkItemName,
                    stepNumber = step.StepNumber,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new StepJournal(step.WorkItemName, step.StepNumber, Outcome: null)),
            CompleteStepPayload done => new CompleteStepCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.StepCompleted, JsonSerializer.Serialize(new
                {
                    workItemName = done.WorkItemName,
                    outcome = "completed",
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                done.WorkItemName,
                "completed"),
            PublishArtifactPayload publish => new PublishArtifactCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ArtifactPublished, JsonSerializer.Serialize(new
                {
                    workItemName = publish.WorkItemName,
                    artifactType = publish.ArtifactType,
                    offeringId = publish.OfferingId,
                    content = publish.Content,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new PublishedArtifact(publish.WorkItemName, publish.ArtifactType, publish.OfferingId, publish.Content)),
            _ => throw new InvalidOperationException("Envelope stage should have rejected this payload."),
        };

        var outcome = _store.Commit(epoch, request);
        return outcome.Kind switch
        {
            CommitOutcomeKind.Committed => Accepted(record, outcome.State, trace),
            CommitOutcomeKind.Duplicate => FromRecord(outcome.Record!, command.ExecutionId),
            CommitOutcomeKind.StaleEpoch => Stale(trace),
            CommitOutcomeKind.Conflict => ConflictAtApply(trace),
            _ => throw new InvalidOperationException($"Unexpected commit outcome {outcome.Kind}."),
        };
    }

    private AdmissionResult? Earlier(CommandEnvelope command)
    {
        if (!command.Tenant.IsPresent || string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            return null;
        }

        var existing = _store.FindIdempotency(command.Tenant, command.IdempotencyKey);
        return existing is null ? null : FromRecord(existing, command.ExecutionId);
    }

    private AdmissionResult FromRecord(IdempotencyRecord record, ExecutionId? executionId = null)
    {
        ExecutionState? state = null;
        if (record.Accepted && executionId is { } id)
        {
            state = _store.FindExecution(id);
        }

        return new AdmissionResult(
            record.Accepted,
            Duplicate: true,
            record.DecidingStage,
            record.Rule,
            record.RejectionCode,
            record.Message,
            state,
            [new StageTrace(AdmissionStage.Deduplication, "idempotency-key", StageOutcome.Passed)]);
    }

    private bool TryCheckEnvelope(CommandEnvelope command, out CheckProblem problem)
    {
        if (!command.Id.IsPresent || !command.Tenant.IsPresent || !command.ExecutionId.IsPresent || !command.CorrelationId.IsPresent)
        {
            problem = new CheckProblem("missing-identity", "Command id, tenant, execution id and correlation id are required.");
            return false;
        }

        if (command.Issuer is null || !command.Issuer.Id.IsPresent || !Enum.IsDefined(command.Issuer.Origin))
        {
            problem = new CheckProblem("missing-issuer", "A command needs an issuer principal.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(command.IdempotencyKey) || command.IdempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            problem = new CheckProblem("bad-idempotency-key", "Idempotency key must be 1 to 256 characters.");
            return false;
        }

        if (command.TypeVersion != SupportedTypeVersion)
        {
            problem = new CheckProblem("unknown-type-version", $"Command type version {command.TypeVersion} is not supported.");
            return false;
        }

        if (command.ExpectedRevision is < 0)
        {
            problem = new CheckProblem("negative-revision", "Expected revision cannot be negative.");
            return false;
        }

        if (command.Target is null
            || command.Target.Kind != SubjectKinds.Execution
            || command.Target.Id != command.ExecutionId.Value)
        {
            problem = new CheckProblem("target-mismatch", "Target must be this command's execution.");
            return false;
        }

        return PayloadMatches(command, out problem);
    }

    private static bool PayloadMatches(CommandEnvelope command, out CheckProblem problem)
    {
        switch (command.Type)
        {
            case CommandTypes.StartExecution when command.Payload is StartExecutionPayload start:
                return CheckText(start.ApplicationName, "application-name", "Application name", MaxNameLength, out problem);
            case CommandTypes.CancelExecution when command.Payload is CancelExecutionPayload cancel:
                return CheckText(cancel.Reason, "reason", "Cancel reason", MaxReasonLength, out problem);
            case CommandTypes.BeginModelCall when command.Payload is BeginModelCallPayload begin:
                return CheckText(begin.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(begin.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(begin.IdempotencyKey, "idempotency-key", "Model call idempotency key", MaxIdempotencyKeyLength, out problem);
            case CommandTypes.CompleteModelCall when command.Payload is CompleteModelCallPayload done:
                return CheckText(done.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(done.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(done.Content, "content", "Model response", MaxPayloadChars, out problem);
            case CommandTypes.BeginStep when command.Payload is BeginStepPayload begin:
                if (begin.StepNumber != 1)
                {
                    problem = new CheckProblem("step-number", "This slice records only step 1.");
                    return false;
                }

                return CheckText(begin.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem);
            case CommandTypes.CompleteStep when command.Payload is CompleteStepPayload complete:
                return CheckText(complete.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem);
            case CommandTypes.PublishArtifact when command.Payload is PublishArtifactPayload publish:
                return CheckText(publish.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(publish.ArtifactType, "artifact-type", "Artifact type", MaxNameLength, out problem)
                    && CheckText(publish.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(publish.Content, "content", "Artifact content", MaxPayloadChars, out problem);
            case CommandTypes.StartExecution:
            case CommandTypes.CancelExecution:
            case CommandTypes.BeginModelCall:
            case CommandTypes.CompleteModelCall:
            case CommandTypes.BeginStep:
            case CommandTypes.CompleteStep:
            case CommandTypes.PublishArtifact:
                problem = new CheckProblem("payload-type-mismatch", "Payload does not match the command type.");
                return false;
            default:
                problem = new CheckProblem("unknown-command-type", $"Command type '{command.Type}' is not known.");
                return false;
        }
    }

    private static bool CheckText(string? value, string emptyRule, string label, int maxField, out CheckProblem problem)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            problem = new CheckProblem(emptyRule, $"{label} is required.");
            return false;
        }

        if (value.Length > MaxPayloadChars)
        {
            problem = new CheckProblem("payload-too-large", $"{label} exceeds the {MaxPayloadChars} character payload limit.");
            return false;
        }

        if (value.Length > maxField)
        {
            problem = new CheckProblem("field-too-long", $"{label} exceeds {maxField} characters.");
            return false;
        }

        problem = default;
        return true;
    }

    private bool TryCheckState(CommandEnvelope command, out CheckProblem problem)
    {
        // A row owned by another tenant is not visible. Cancel looks like a missing execution.
        // Start still fails later as "already exists", and the message does not name the owner.
        var row = _store.FindExecution(command.ExecutionId);
        var visible = row is not null && row.Tenant == command.Tenant ? row : null;

        switch (command.Payload)
        {
            case StartExecutionPayload when row is not null:
                problem = new CheckProblem("execution-exists", "An execution with this id already exists.");
                return false;
            case StartExecutionPayload when command.ExpectedRevision is not null && command.ExpectedRevision != 0:
                problem = new CheckProblem("revision-mismatch", "StartExecution expects no revision, or revision 0.");
                return false;
            case CancelExecutionPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case CancelExecutionPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case CancelExecutionPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "CancelExecution requires the expected revision.");
                return false;
            case CancelExecutionPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case BeginModelCallPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case BeginModelCallPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case BeginModelCallPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "BeginModelCall requires the expected revision.");
                return false;
            case BeginModelCallPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case BeginModelCallPayload begin when visible.ModelCalls.Any(c => c.WorkItemName == begin.WorkItemName):
                problem = new CheckProblem("model-call-exists", "This work item already has a model call.");
                return false;
            case CompleteModelCallPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case CompleteModelCallPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case CompleteModelCallPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "CompleteModelCall requires the expected revision.");
                return false;
            case CompleteModelCallPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case CompleteModelCallPayload done when visible.ModelCalls.FirstOrDefault(c => c.WorkItemName == done.WorkItemName) is null:
                problem = new CheckProblem("model-call-missing", "This work item has no model call to complete.");
                return false;
            case CompleteModelCallPayload done when visible.ModelCalls.First(c => c.WorkItemName == done.WorkItemName).OfferingId != done.OfferingId:
                problem = new CheckProblem("offering-mismatch", "The offering does not match the journaled model call.");
                return false;
            case CompleteModelCallPayload done when visible.ModelCalls.First(c => c.WorkItemName == done.WorkItemName).Content is not null:
                problem = new CheckProblem("model-call-completed", "This model call already has a recorded response.");
                return false;
            case PublishArtifactPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case PublishArtifactPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case PublishArtifactPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "PublishArtifact requires the expected revision.");
                return false;
            case PublishArtifactPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case PublishArtifactPayload publish when visible.Artifacts.Any(a => a.WorkItemName == publish.WorkItemName):
                problem = new CheckProblem("artifact-exists", "This work item already has a published artifact.");
                return false;
            case BeginStepPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case BeginStepPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case BeginStepPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "BeginStep requires the expected revision.");
                return false;
            case BeginStepPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case BeginStepPayload begin when visible.Steps.Any(s => s.WorkItemName == begin.WorkItemName):
                problem = new CheckProblem("step-exists", "This work item already has a step.");
                return false;
            case CompleteStepPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case CompleteStepPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case CompleteStepPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "CompleteStep requires the expected revision.");
                return false;
            case CompleteStepPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case CompleteStepPayload done when visible.Steps.FirstOrDefault(s => s.WorkItemName == done.WorkItemName) is null:
                problem = new CheckProblem("step-missing", "This work item has no step to complete.");
                return false;
            case CompleteStepPayload done when visible.Steps.First(s => s.WorkItemName == done.WorkItemName).Outcome is not null:
                problem = new CheckProblem("step-completed", "This step is already complete.");
                return false;
            case CompleteStepPayload done when visible.Artifacts.All(a => a.WorkItemName != done.WorkItemName):
                problem = new CheckProblem("artifact-missing", "A step completes only after its artifact is published.");
                return false;
            default:
                problem = default;
                return true;
        }
    }

    private AdmissionResult Reject(
        long epoch,
        CommandEnvelope command,
        AdmissionStage stage,
        string rule,
        string code,
        string message,
        List<StageTrace> trace,
        bool appendToExecution)
    {
        trace.Add(new StageTrace(stage, rule, StageOutcome.Rejected));
        if (!CanRecord(command))
        {
            return new AdmissionResult(false, false, stage, rule, code, message, null, trace);
        }

        var record = Remember(command, accepted: false, stage, rule, code, message);
        var outcome = _store.Commit(epoch, new RecordRejectionCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.CommandRejected, JsonSerializer.Serialize(new
            {
                commandId = command.Id.Value,
                commandType = command.Type,
                stage = stage.ToString(),
                rule,
                code,
            })),
            appendToExecution));

        return outcome.Kind switch
        {
            CommitOutcomeKind.Committed => new AdmissionResult(
                false,
                false,
                stage,
                rule,
                code,
                message,
                appendToExecution ? outcome.State : null,
                trace),
            CommitOutcomeKind.Duplicate => FromRecord(outcome.Record!, command.ExecutionId),
            CommitOutcomeKind.StaleEpoch => Stale(trace),
            CommitOutcomeKind.Conflict => ConflictAtApply(trace),
            _ => throw new InvalidOperationException($"Unexpected commit outcome {outcome.Kind}."),
        };
    }

    private static bool CanRecord(CommandEnvelope command) =>
        command.Tenant.IsPresent
        && command.ExecutionId.IsPresent
        && command.Issuer is { Id.IsPresent: true }
        && command.Target is not null
        && !string.IsNullOrWhiteSpace(command.IdempotencyKey)
        && command.IdempotencyKey.Length <= MaxIdempotencyKeyLength;

    private AdmissionResult Accepted(IdempotencyRecord record, ExecutionState? state, List<StageTrace> trace)
    {
        trace.Add(new StageTrace(AdmissionStage.Apply, "applied", StageOutcome.Passed));
        return new AdmissionResult(true, false, record.DecidingStage, record.Rule, null, record.Message, state, trace);
    }

    private static AdmissionResult Stale(List<StageTrace> trace)
    {
        trace.Add(new StageTrace(AdmissionStage.Apply, "stale-epoch", StageOutcome.Rejected));
        return new AdmissionResult(
            false,
            false,
            AdmissionStage.Apply,
            "stale-epoch",
            "conflict",
            "The owning kernel epoch changed before the decision could commit.",
            null,
            trace);
    }

    private static AdmissionResult ConflictAtApply(List<StageTrace> trace)
    {
        trace.Add(new StageTrace(AdmissionStage.Apply, "concurrent-modification", StageOutcome.Rejected));
        return new AdmissionResult(
            false,
            false,
            AdmissionStage.Apply,
            "concurrent-modification",
            "conflict",
            "Execution state changed before the command could commit. Retry it.",
            null,
            trace);
    }

    private static IdempotencyRecord Remember(
        CommandEnvelope command,
        bool accepted,
        AdmissionStage stage,
        string rule,
        string? rejectionCode,
        string message) =>
        new(command.Tenant, command.IdempotencyKey, accepted, stage, rule, rejectionCode, message);

    private PendingEvent EventFor(CommandEnvelope command, string type, string payloadJson)
    {
        if (command.Issuer is null || command.Target is null)
        {
            throw new InvalidOperationException("Cannot record an event for a command with no issuer or target.");
        }

        return new PendingEvent(
            _ids.Next(),
            type,
            SupportedTypeVersion,
            command.Target,
            command.Issuer,
            command.CorrelationId,
            command.Id.Value,
            payloadJson,
            _clock.GetUtcNow());
    }

    private static string AutonomyKey(string type) => type switch
    {
        CommandTypes.PublishArtifact => "publish",
        CommandTypes.BeginModelCall or CommandTypes.CompleteModelCall => "call",
        CommandTypes.BeginStep or CommandTypes.CompleteStep => "step",
        CommandTypes.StartExecution => "start",
        CommandTypes.CancelExecution => "cancel",
        _ => type,
    };

    private static string ActionFor(string type) => type switch
    {
        CommandTypes.StartExecution => AdmissionActions.StartExecution,
        CommandTypes.CancelExecution => AdmissionActions.CancelExecution,
        CommandTypes.PublishArtifact => AdmissionActions.PublishArtifact,
        CommandTypes.BeginModelCall => AdmissionActions.ModelCall,
        CommandTypes.CompleteModelCall => AdmissionActions.ModelCall,
        CommandTypes.BeginStep => AdmissionActions.RecordStep,
        CommandTypes.CompleteStep => AdmissionActions.RecordStep,
        _ => type,
    };

    private readonly record struct CheckProblem(string Rule, string Message);
}
