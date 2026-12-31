using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentOS.Abstractions;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Admission;

/// <summary>
/// The only way to change execution state (ADR-0004). Every stage runs in the fixed order;
/// approval routing is a no-op until a stage asks for approval. Admission never calls a model
/// or another service. Safe to call concurrently: the store's fenced, revision-checked commit
/// decides between racing commands, and the loser gets a <c>conflict</c> that wrote nothing.
/// </summary>
public sealed class AdmissionPipeline
{
    public const int MaxIdempotencyKeyLength = 256;
    public const int MaxNameLength = 256;
    public const int MaxReasonLength = 1024;
    public const int MaxPayloadChars = 65_536;

    /// <summary>The most of a command's output that is journaled: what fits an answer, with room for the line that says how it ended.</summary>
    public const int MaxCommandOutputChars = MaxPayloadChars - 512;
    /// <summary>Maximum size of an execution's starting input text, allowing long documents via --input-file.</summary>
    public const int MaxExecutionInputChars = 1_000_000;
    /// <summary>The longest question an agent may ask, and the most choices it may offer, each at most <see cref="MaxChoiceChars"/> (ADR-0056).</summary>
    public const int MaxQuestionChars = 2_000;
    public const int MaxChoices = 10;
    public const int MaxChoiceChars = 200;
    /// <summary>The longest answer a person may give. The runtime shows the model a shorter cut of it (ADR-0056, decision 11).</summary>
    public const int MaxAnswerChars = 16_000;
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

    /// <summary>The clock that stamps events and decides whether a timer is due. A runtime waits by the same one.</summary>
    public TimeProvider Clock => _clock;

    /// <summary>
    /// Whether a principal holds a grant of <paramref name="action"/> now, for any of <paramref name="resources"/>. For checks
    /// that are not commands, such as reading an execution (ADR-0046).
    /// </summary>
    public bool Permits(TenantId tenant, PrincipalId principal, string action, IReadOnlyCollection<string> resources) =>
        _catalog.IsKnown(tenant, principal) && _catalog.HasGrant(tenant, principal, action, resources, _clock.GetUtcNow());

    /// <summary>
    /// The resources a command names for its grant: its execution, and for a start its application too. Only what the command
    /// carries counts, because permission is decided before the execution is read (ADR-0004).
    /// </summary>
    private static string[] ResourcesOf(CommandEnvelope command) =>
        command.Payload is StartExecutionPayload start
            ? [ResourcePattern.Execution(command.ExecutionId.Value), ResourcePattern.Application(start.ApplicationName)]
            : [ResourcePattern.Execution(command.ExecutionId.Value)];

    /// <summary>Lets a runtime ask before sending <see cref="CommandTypes.RecordBudgetThreshold"/>; admission still checks.</summary>
    public bool ThresholdCrossed(ExecutionState state) => _catalog.ThresholdCrossed(state);

    /// <summary>Reads an execution's committed events after <paramref name="afterSequence"/>, in sequence order (ADR-0047).</summary>
    public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(
        ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
        _store.ExecutionEventsAsync(id, afterSequence, cancellationToken);

    /// <summary>Reads the current committed state of an execution, or null when it does not exist.</summary>
    public Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) =>
        _store.FindExecutionAsync(id, cancellationToken);

    public async Task<AdmissionResult> SubmitAsync(CommandEnvelope command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var activity = Telemetry.ActivitySource.StartActivity("kernel.admission");
        activity?.SetTag("command.type", command.Type);
        activity?.SetTag("tenant", command.Tenant.Value);

        // Captured once. A lease loss after this point fails the commit closed.
        var epoch = await _store.GetEpochAsync(cancellationToken).ConfigureAwait(false);
        var trace = new List<StageTrace>();

        if (command.IdempotencyKey?.StartsWith(ApprovalRequest.ResolutionKeyPrefix, StringComparison.Ordinal) == true)
        {
            trace.Add(new StageTrace(AdmissionStage.Envelope, "reserved-key", StageOutcome.Rejected));
            return new AdmissionResult(false, false, AdmissionStage.Envelope, "reserved-key", "invalid",
                "The idempotency key is reserved for approval resolution.", null, trace);
        }

        var earlier = await EarlierAsync(command, cancellationToken).ConfigureAwait(false);
        if (earlier is not null)
        {
            return earlier;
        }

        if (!TryCheckEnvelope(command, out var problem))
        {
            return await RejectAsync(epoch, command, AdmissionStage.Envelope, problem.Rule, "invalid", problem.Message, trace, appendToExecution: false, cancellationToken).ConfigureAwait(false);
        }

        trace.Add(new StageTrace(AdmissionStage.Envelope, "envelope-valid", StageOutcome.Passed));
        trace.Add(new StageTrace(AdmissionStage.Deduplication, "first-delivery", StageOutcome.Passed));

        if (command.Issuer is null || !_catalog.IsKnown(command.Tenant, command.Issuer.Id))
        {
            return await RejectAsync(epoch, command, AdmissionStage.Authentication, "issuer-unknown", "unauthenticated", "Issuer is not a known principal.", trace, appendToExecution: false, cancellationToken).ConfigureAwait(false);
        }

        trace.Add(new StageTrace(AdmissionStage.Authentication, "issuer-known", StageOutcome.Passed));

        return await EvaluateFromPermissionAsync(epoch, command, trace, satisfiedApproval: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs admission from stage 4 (Permission) through stage 10 (Apply). Used for normal commands after authentication,
    /// and to re-admit a parked command from stage 4 after a person approves it (ADR-0056, decision 4).
    /// </summary>
    private async Task<AdmissionResult> EvaluateFromPermissionAsync(
        long epoch, CommandEnvelope command, List<StageTrace> trace, ApprovalRequest? satisfiedApproval, CancellationToken cancellationToken)
    {
        // Permission uses the catalog only. It must not read the execution, so a missing grant
        // looks the same whether or not the target exists (ADR-0004: permission before state).
        var action = ActionFor(command.Type);
        if (!_catalog.HasGrant(command.Tenant, command.Issuer!.Id, action, ResourcesOf(command), _clock.GetUtcNow()))
        {
            return await RejectAsync(epoch, command, AdmissionStage.Permission, "no-grant", "forbidden", "Issuer has no grant for this action in this tenant.", trace, appendToExecution: satisfiedApproval is not null, cancellationToken).ConfigureAwait(false);
        }

        trace.Add(new StageTrace(AdmissionStage.Permission, "grant-matched", StageOutcome.Passed));

        // A row owned by another tenant is not visible. Cancel looks like a missing execution.
        // Start still fails later as "already exists", and the message does not name the owner.
        var row = await _store.FindExecutionAsync(command.ExecutionId, cancellationToken).ConfigureAwait(false);
        var visible = row is not null && row.Tenant == command.Tenant ? row : null;
        if (!TryCheckState(command, row, visible, out var stateProblem) || !TryCheckReaction(command, visible, out stateProblem))
        {
            // Not due yet is no decision either: the sender's clock may be ahead, and the timer must still fire under this key later.
            if (stateProblem.Rule is "revision-mismatch" or TimerNotDue)
            {
                // A stale view, not a decision: nothing is written and the key stays free, so the
                // caller retries at the current revision with the same key (Runtime §10).
                return Conflict(trace, AdmissionStage.StateValidity, stateProblem.Rule, stateProblem.Message, visible);
            }

            return await RejectAsync(epoch, command, AdmissionStage.StateValidity, stateProblem.Rule, "conflict", stateProblem.Message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
        }

        if (command.Payload is ProposeSplitPayload sized && !TryCheckSplitLimits(sized, visible!, out var limitProblem))
        {
            return await RejectAsync(epoch, command, AdmissionStage.StateValidity, limitProblem.Rule, "conflict", limitProblem.Message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
        }

        if (command.Payload is RecordToolAnswerPayload told && await IsStillForAPersonAsync(visible!, told, cancellationToken).ConfigureAwait(false))
        {
            return await RejectAsync(epoch, command, AdmissionStage.StateValidity, "tool-approval-open", "conflict",
                "This tool call waits for a person's decision, or was approved.", trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
        }

        trace.Add(new StageTrace(AdmissionStage.StateValidity, "state-allows", StageOutcome.Passed));

        // One command or one tool is checked under its own action, together with the rules for all of them (ADR-0058, ADR-0064).
        var checkedAction = command.Payload switch
        {
            RunCommandPayload named => AdmissionActions.RunCommand(named.CommandName),
            InvokeCapabilityPayload named => AdmissionActions.InvokeTool(named.Capability),
            _ => action,
        };

        // A declared command is checked whoever sends it: it always runs as the agent of its open step (ADR-0058, decision 5).
        if (command.Issuer.Origin == CommandOrigin.Agent || command.Payload is RunCommandPayload)
        {
            // Declared command checks run at the autonomy stage before anything runs (ADR-0058, decision 5).
            if (command.Payload is RunCommandPayload runCmd)
            {
                var declared = _catalog.Command(runCmd.CommandName);
                if (declared is null)
                {
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, "command-undeclared", "autonomy",
                        $"Command '{runCmd.CommandName}' is not declared by this application.", trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
                }

                var runDecision = _catalog.AutonomyFor(command.Issuer.Id, checkedAction);
                if (runDecision is not (AutonomyDecision.Allow or AutonomyDecision.RequireApproval))
                {
                    var (rule, message) = runDecision switch
                    {
                        AutonomyDecision.Deny => ("autonomy-deny", $"The agent's autonomy denies running command '{runCmd.CommandName}'."),
                        _ => ("default-deny", $"The agent has no allow rule for running command '{runCmd.CommandName}'."),
                    };
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, rule, "autonomy", message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
                }

                // Before any approval, so a person is never asked about a command that cannot run.
                if (!TryCheckCommandParameters(declared, runCmd, out var paramProblem))
                {
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, paramProblem.Rule, "autonomy",
                        paramProblem.Message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
                }

                if (runDecision == AutonomyDecision.RequireApproval)
                {
                    var (role, timeout) = _catalog.AutonomyApprovalFor(command.Issuer.Id, checkedAction);
                    if (IsApprovalSatisfied(visible, satisfiedApproval, AdmissionStage.Autonomy, role ?? "approver", command))
                    {
                        trace.Add(new StageTrace(AdmissionStage.Autonomy, "approval-satisfied", StageOutcome.Passed));
                    }
                    else if (visible is not null)
                    {
                        return await ParkForApprovalAsync(epoch, command, visible, AdmissionStage.Autonomy, "require-approval", role ?? "approver", timeout, trace, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        return await RejectAsync(epoch, command, AdmissionStage.Autonomy, "require-approval", "autonomy",
                            "This action requires approval, which cannot be parked without a running execution.", trace, appendToExecution: false, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (runDecision == AutonomyDecision.Allow)
                {
                    trace.Add(new StageTrace(AdmissionStage.Autonomy, "autonomy-allows", StageOutcome.Passed));
                }
            }
            else
            {
            // A message is checked against its recipient (ADR-0042).
            var autonomyAction = command.Payload is PostInteractionPayload posted ? AdmissionActions.MessageTo(posted.Recipient) : checkedAction;
            var decision = _catalog.AutonomyFor(command.Issuer.Id, autonomyAction);
            if (decision == AutonomyDecision.RequireApproval)
            {
                var (role, timeout) = _catalog.AutonomyApprovalFor(command.Issuer.Id, autonomyAction);
                if (IsApprovalSatisfied(visible, satisfiedApproval, AdmissionStage.Autonomy, role ?? "approver", command))
                {
                    trace.Add(new StageTrace(AdmissionStage.Autonomy, "approval-satisfied", StageOutcome.Passed));
                }
                else if (visible is not null)
                {
                    return await ParkForApprovalAsync(epoch, command, visible, AdmissionStage.Autonomy, "require-approval", role ?? "approver", timeout, trace, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, "require-approval", "autonomy", "This action requires approval, which cannot be parked without a running execution.", trace, appendToExecution: false, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (decision != AutonomyDecision.Allow)
            {
                var (rule, message) = decision switch
                {
                    AutonomyDecision.Deny => ("autonomy-deny", "The agent's autonomy denies this action."),
                    _ => ("default-deny", "The agent has no allow rule for this action."),
                };
                if (command.Payload is DelegatePayload or AcceptDelegationPayload or DelegateExternalPayload)
                {
                    rule = "delegate-denied";
                }
                return await RejectAsync(epoch, command, AdmissionStage.Autonomy, rule, "autonomy", message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
            }

            // A question needs someone who may answer it: an allow without a role asks no one (ADR-0056, decision 8).
            if (command.Payload is AskQuestionPayload && _catalog.AskRoleFor(command.Issuer.Id) is null)
            {
                return await RejectAsync(epoch, command, AdmissionStage.Autonomy, "ask-no-role", "autonomy",
                    "The agent's ask rule names no role, so no one may answer.", trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
            }

            // A split is also bounded by the depth its agent's rule allows (ADR-0043 decision 3).
            if (command.Payload is ProposeSplitPayload split && visible is not null)
            {
                var depth = visible.DepthOf(split.ParentWorkItem) + 1;
                var allowed = _catalog.SplitDepthFor(command.Issuer.Id);
                if (depth > allowed)
                {
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, "split-too-deep", "autonomy",
                        $"The split would create items at depth {depth}; the agent's autonomy allows splits to depth {allowed}.", trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
                }
            }

            // A delegation is bounded by its delegator's depth and the smallest one along its chain, then by the space and the
            // authority rules (ADR-0051, rules 2 to 4). An acceptance is checked again against the delegator of its proposal.
            if (command.Payload is DelegatePayload delegation && visible is not null)
            {
                if (DelegationRefusal(command.Issuer.Id, new PrincipalId(delegation.Delegatee), command.Tenant, visible,
                    visible.DelegationsOf(delegation.WorkItemName), newLink: true) is { } refusal)
                {
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, refusal.Rule, "autonomy", refusal.Message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (command.Payload is AcceptDelegationPayload acceptance && visible?.PendingDelegationOf(acceptance.WorkItemName) is { } proposal)
            {
                if (DelegationRefusal(new PrincipalId(proposal.From), new PrincipalId(proposal.To), command.Tenant, visible!, [], newLink: false) is { } refusal)
                {
                    return await RejectAsync(epoch, command, AdmissionStage.Autonomy, refusal.Rule, "autonomy", refusal.Message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
                }
            }

            if (decision == AutonomyDecision.Allow)
            {
                trace.Add(new StageTrace(AdmissionStage.Autonomy, "autonomy-allows", StageOutcome.Passed));
            }
            }
        }
        else
        {
            trace.Add(new StageTrace(AdmissionStage.Autonomy, "not-agent-origin", StageOutcome.Passed));
        }

        var policy = _catalog.PolicyFor(checkedAction);
        if (policy == PolicyDecision.Deny)
        {
            return await RejectAsync(epoch, command, AdmissionStage.Policy, "policy-deny", "policy", "Policy denies this action.", trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
        }

        if (policy == PolicyDecision.RequireApproval)
        {
            var (role, timeout) = _catalog.PolicyApprovalFor(checkedAction);
            if (IsApprovalSatisfied(visible, satisfiedApproval, AdmissionStage.Policy, role ?? "approver", command))
            {
                trace.Add(new StageTrace(AdmissionStage.Policy, "approval-satisfied", StageOutcome.Passed));
            }
            else if (visible is not null)
            {
                return await ParkForApprovalAsync(epoch, command, visible, AdmissionStage.Policy, "require-approval", role ?? "approver", timeout, trace, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                return await RejectAsync(epoch, command, AdmissionStage.Policy, "require-approval", "policy", "Policy requires approval, which cannot be parked without a running execution.", trace, appendToExecution: false, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            trace.Add(new StageTrace(AdmissionStage.Policy, "policy-allows", StageOutcome.Passed));
        }
        if (command.Type == CommandTypes.BeginModelCall)
        {
            // Read from the same revision the commit is checked against, so a racing call cannot overspend.
            var recorded = visible?.ModelCalls.Count ?? 0;
            switch (_catalog.ReserveModelCall(recorded))
            {
                case ModelCallBudgetDecision.Unevaluable:
                    return await RejectAsync(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "budget-unevaluable",
                        "budget",
                        "The model-call budget cannot be evaluated yet.",
                        trace,
                        appendToExecution: true,
                        cancellationToken).ConfigureAwait(false);
                case ModelCallBudgetDecision.Exhausted:
                    return await RejectAsync(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "budget-exhausted",
                        "budget",
                        "The model-call budget is exhausted.",
                        trace,
                        appendToExecution: true,
                        cancellationToken).ConfigureAwait(false);
                case ModelCallBudgetDecision.Reserve:
                    trace.Add(new StageTrace(AdmissionStage.Budget, "budget-reserved", StageOutcome.Passed));
                    break;
                default:
                    trace.Add(new StageTrace(AdmissionStage.Budget, "no-model-call-limit", StageOutcome.Passed));
                    break;
            }
        }
        else if (command.Payload is ProposeRepairPayload repair)
        {
            // Nothing is reserved here, and each call of the repair is checked again. This stops a repair that could not finish (ADR-0063, point 10).
            if (RepairBudgetProblem(repair.Need, visible!) is { } unaffordable)
            {
                return await RejectAsync(epoch, command, AdmissionStage.Budget, unaffordable.Rule, "budget", unaffordable.Message, trace, appendToExecution: true, cancellationToken).ConfigureAwait(false);
            }

            trace.Add(new StageTrace(AdmissionStage.Budget, "repair-fits-budget", StageOutcome.Passed));
        }
        else
        {
            trace.Add(new StageTrace(AdmissionStage.Budget, "no-reservation", StageOutcome.Passed));
        }

        if (command.Type == CommandTypes.BeginModelCall && _catalog.HasMoneyLimit)
        {
            var reservation = (BeginModelCallPayload)command.Payload;
            var committed = visible?.MoneyCommitted(reservation.WorkItemName, reservation.Turn) ?? 0m;
            switch (_catalog.ReserveMoney(committed, reservation.ReserveUsd))
            {
                case ModelCallBudgetDecision.Unevaluable:
                    return await RejectAsync(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "budget-unevaluable",
                        "budget",
                        "The money budget cannot be checked: the call names no cost reservation, or the limit cannot be read.",
                        trace,
                        appendToExecution: true,
                        cancellationToken).ConfigureAwait(false);
                case ModelCallBudgetDecision.Exhausted:
                    return await RejectAsync(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "money-exhausted",
                        "budget",
                        "The call's reservation would exceed the money budget.",
                        trace,
                        appendToExecution: true,
                        cancellationToken).ConfigureAwait(false);
                case ModelCallBudgetDecision.Reserve:
                    trace.Add(new StageTrace(AdmissionStage.Budget, "money-reserved", StageOutcome.Passed));
                    break;
            }
        }
        else if (command.Type == CommandTypes.DelegateExternal && _catalog.HasMoneyLimit)
        {
            // The declared price is the task's worst case: A2A reports no cost, so it is all the budget can hold (ADR-0055, point 1).
            var external = (DelegateExternalPayload)command.Payload;
            var price = _catalog.ExternalAgent(external.Agent)!.PricePerTaskUsd;
            if (_catalog.ReserveMoney(visible?.MoneyCommitted() ?? 0m, price) != ModelCallBudgetDecision.Reserve)
            {
                return await RejectAsync(
                    epoch,
                    command,
                    AdmissionStage.Budget,
                    "money-exhausted",
                    "budget",
                    $"The delegation's price of {price} USD would exceed the money budget.",
                    trace,
                    appendToExecution: true,
                    cancellationToken).ConfigureAwait(false);
            }

            trace.Add(new StageTrace(AdmissionStage.Budget, "money-reserved", StageOutcome.Passed));
        }
        else if (command.Type == CommandTypes.CompleteModelCall && _catalog.HasMoneyLimit)
        {
            // The money is already spent, so settling is never refused: that would discard a paid response and
            // leave its cost unrecorded. An overrun counts toward the limit and stops the next reservation.
            var done = (CompleteModelCallPayload)command.Payload;
            var open = visible?.ModelCallOf(done.WorkItemName);
            var spentByOthers = visible is null
                ? 0m
                : visible.MoneyCommitted() - (open?.ActualUsd ?? open?.ReservedUsd ?? 0m);
            if (spentByOthers < 0m)
            {
                spentByOthers = 0m;
            }

            var overrun = _catalog.ReserveMoney(spentByOthers, done.ActualUsd ?? open?.ReservedUsd) == ModelCallBudgetDecision.Exhausted;
            trace.Add(new StageTrace(AdmissionStage.Budget, overrun ? "money-overrun" : "money-settled", StageOutcome.Passed));
        }

        if (command.Payload is BeginModelCallPayload assignment && _catalog.HasAssignmentSpendLimit(command.Issuer.Id))
        {
            // The caller and its reservation are journaled by the same revision-checked commit.
            // A competing command must re-read the journal before it can reserve against this cap.
            var committed = visible!.AssignmentMoneyCommitted(assignment.WorkItemName, command.Issuer.Id, assignment.Turn);
            var decision = _catalog.ReserveAssignmentSpend(command.Issuer.Id, committed, assignment.ReserveUsd);
            if (decision is ModelCallBudgetDecision.Unevaluable or ModelCallBudgetDecision.Exhausted)
            {
                var (rule, message) = decision == ModelCallBudgetDecision.Exhausted
                    ? ("assignment-spend-exhausted", "The call's reservation would exceed this agent's assignment spend limit.")
                    : ("assignment-spend-unevaluable", "The agent's assignment spend cannot be checked: the limit, prior cost or reservation is unknown.");
                return await RejectAsync(epoch, command, AdmissionStage.Budget, rule, "budget", message, trace,
                    appendToExecution: true, cancellationToken, expectedRevision: visible.Revision).ConfigureAwait(false);
            }

            trace.Add(new StageTrace(AdmissionStage.Budget, "assignment-spend-reserved", StageOutcome.Passed));
        }

        if (command.Type == CommandTypes.BeginModelCall && _catalog.HasTokenLimit)
        {
            var reservation = (BeginModelCallPayload)command.Payload;
            var committed = visible?.TokensCommitted() ?? 0;
            switch (_catalog.ReserveTokens(committed, reservation.ReserveTokens))
            {
                case ModelCallBudgetDecision.Unevaluable:
                    return await RejectAsync(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "budget-unevaluable",
                        "budget",
                        "The token budget cannot be checked: the call names no token reservation, or the limit cannot be read.",
                        trace,
                        appendToExecution: true,
                        cancellationToken).ConfigureAwait(false);
                case ModelCallBudgetDecision.Exhausted:
                    return await RejectAsync(
                        epoch,
                        command,
                        AdmissionStage.Budget,
                        "tokens-exhausted",
                        "budget",
                        "The call's reservation would exceed the token budget.",
                        trace,
                        appendToExecution: true,
                        cancellationToken).ConfigureAwait(false);
                case ModelCallBudgetDecision.Reserve:
                    trace.Add(new StageTrace(AdmissionStage.Budget, "tokens-reserved", StageOutcome.Passed));
                    break;
            }
        }
        else if (command.Type == CommandTypes.CompleteModelCall && _catalog.HasTokenLimit)
        {
            // Usage is already spent, so settling is never refused. Unknown usage keeps the whole reservation.
            var done = (CompleteModelCallPayload)command.Payload;
            var open = visible?.ModelCallOf(done.WorkItemName);
            var spentByOthers = visible is null
                ? 0L
                : visible.TokensCommitted() - (open?.ActualTokens ?? open?.ReservedTokens ?? 0);
            if (spentByOthers < 0)
            {
                spentByOthers = 0;
            }

            var settled = done.ActualTokens ?? open?.ReservedTokens;
            var overrun = _catalog.ReserveTokens(spentByOthers, settled) == ModelCallBudgetDecision.Exhausted;
            trace.Add(new StageTrace(AdmissionStage.Budget, overrun ? "tokens-overrun" : "tokens-settled", StageOutcome.Passed));
        }

        trace.Add(new StageTrace(AdmissionStage.ApprovalRouting, "no-approval-required", StageOutcome.Passed));

        return await ApplyAsync(epoch, command, trace, visible, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AdmissionResult> ApplyAsync(long epoch, CommandEnvelope command, List<StageTrace> trace, ExecutionState? visible, CancellationToken cancellationToken)
    {
        if (command.Payload is DecideApprovalPayload decide)
        {
            return await ApplyDecideApprovalAsync(epoch, command, decide, trace, visible!, cancellationToken).ConfigureAwait(false);
        }

        var splitItems = command.Payload is ProposeSplitPayload proposed ? SplitItemsFor(command, proposed, visible) : [];
        var repairItem = command.Payload is ProposeRepairPayload repairing ? RepairItemFor(repairing, visible!) : null;
        var record = Remember(command, accepted: true, AdmissionStage.Apply, "applied", rejectionCode: null, "Admitted.");
        CommitRequest request = command.Payload switch
        {
            StartExecutionPayload start => new CreateExecutionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ExecutionStarted, StartedEvent(start)),
                start.ApplicationName,
                start.Input,
                start.Package,
                start.Outcome),
            CancelExecutionPayload cancel => new ApplyTransitionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ExecutionCancelled, EndedEvent(visible!, cancel.Reason)),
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
                    fallbackFrom = begin.FallbackFrom,
                    fallbackReason = begin.FallbackReason,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new ModelCallJournal(begin.WorkItemName, begin.OfferingId, begin.IdempotencyKey, Content: null, ReservedUsd: begin.ReserveUsd, Turn: begin.Turn, Inputs: begin.Inputs, Reads: begin.Reads, ReservedTokens: begin.ReserveTokens, RequestedBy: command.Issuer!.Id)),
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
                done.Content,
                done.ActualUsd,
                done.ToolRequests,
                done.ActualTokens),
            InvokeCapabilityPayload invoke => new InvokeCapabilityCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.CapabilityInvocationRecorded, JsonSerializer.Serialize(new
                {
                    workItemName = invoke.WorkItemName,
                    capability = invoke.Capability,
                    effectClass = invoke.EffectClass,
                    idempotencyKey = invoke.IdempotencyKey,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                // Without arguments it is a call from before they were kept. It has no mark, so a run treats it as before (ADR-0064, point 5).
                new CapabilityCallJournal(invoke.WorkItemName, invoke.Capability, invoke.EffectClass, invoke.IdempotencyKey,
                    ArgumentsJson: invoke.ArgumentsJson, Sending: invoke.ArgumentsJson is null ? null : false)),
            BeginCapabilityInvocationPayload sending => new BeginCapabilityInvocationCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.CapabilityInvocationStarted, JsonSerializer.Serialize(new
                {
                    workItemName = sending.WorkItemName,
                    capability = visible!.CapabilityCallOf(sending.WorkItemName, sending.IdempotencyKey)!.Capability,
                    idempotencyKey = sending.IdempotencyKey,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                sending.WorkItemName,
                sending.IdempotencyKey),
            CompleteCapabilityInvocationPayload answer => new CompleteCapabilityInvocationCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.CapabilityInvocationCompleted, JsonSerializer.Serialize(new
                {
                    workItemName = answer.WorkItemName,
                    capability = answer.Capability,
                    idempotencyKey = answer.IdempotencyKey,
                    status = answer.Status,
                    body = answer.Body,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                answer.WorkItemName,
                answer.Capability,
                answer.IdempotencyKey,
                answer.Status,
                answer.Body),
            RecordQualityVerdictPayload verdict => new RecordQualityVerdictCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.QualityVerdictRecorded, JsonSerializer.Serialize(new
                {
                    workItemName = verdict.WorkItemName,
                    draft = verdict.Draft,
                    criterion = verdict.Criterion,
                    outcome = verdict.Outcome,
                    mandatory = verdict.Mandatory,
                    score = verdict.Score,
                    confidence = verdict.Confidence,
                    rationale = verdict.Rationale,
                    evidence = verdict.Evidence,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new QualityVerdict(verdict.WorkItemName, verdict.Draft, verdict.Criterion, verdict.Outcome, verdict.Mandatory,
                    verdict.Score, verdict.Confidence, verdict.Rationale, verdict.Evidence)),
            RecordGateVerdictPayload gate => new RecordGateVerdictCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.GateDecided, JsonSerializer.Serialize(new
                {
                    workItemName = gate.WorkItemName,
                    draft = gate.Draft,
                    contract = gate.Contract,
                    outcome = gate.Outcome,
                    notPassed = gate.NotPassed,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new GateVerdict(gate.WorkItemName, gate.Draft, gate.Contract, gate.Outcome, gate.NotPassed)),
            RecordOutcomeVerdictPayload decided => new RecordOutcomeVerdictCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.OutcomeDecided, JsonSerializer.Serialize(new
                {
                    outcomeName = visible!.Outcome!.Name,
                    workItemName = decided.Artifact.WorkItemName,
                    version = decided.Artifact.Version,
                    contentHash = decided.Artifact.ContentHash,
                    contract = decided.Contract,
                    outcome = decided.Outcome,
                    notPassed = decided.NotPassed,
                    results = decided.Results.Select(result => new
                    {
                        criterion = result.Criterion,
                        outcome = result.Outcome,
                        mandatory = result.Mandatory,
                        score = result.Score,
                        @operator = result.Operator,
                        threshold = result.Threshold,
                        confidence = result.Confidence,
                        rationale = result.Rationale,
                        evidence = result.Evidence,
                    }),
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new OutcomeVerdict(decided.Artifact, decided.Contract, decided.Outcome, decided.NotPassed, decided.Results)),
            DelegatePayload delegation => new DelegateCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.DelegationProposed, JsonSerializer.Serialize(new
                {
                    workItem = delegation.WorkItemName,
                    delegatee = delegation.Delegatee,
                    depth = visible!.DelegationsOf(delegation.WorkItemName).Count + 1,
                    handoff = (delegation.Handoff ?? []).Select(reference => new { workItemName = reference.WorkItemName, version = reference.Version, contentHash = reference.ContentHash }),
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new DelegationLink(
                    delegation.WorkItemName,
                    command.Issuer!.Id.Value,
                    delegation.Delegatee,
                    visible!.DelegationsOf(delegation.WorkItemName).Count + 1,
                    DelegationStatus.Proposed,
                    delegation.Handoff ?? [])),
            DelegateExternalPayload external => DelegateExternalCommitFor(command, record, external),
            RecordExternalDelegationPayload recordedExternal => RecordExternalCommitFor(command, record, visible!, recordedExternal),
            AcceptDelegationPayload acceptance => new AcceptDelegationCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.DelegationAccepted, JsonSerializer.Serialize(new { workItem = acceptance.WorkItemName, delegatee = command.Issuer!.Id.Value })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                acceptance.WorkItemName,
                command.Issuer!.Id.Value),
            ProposeSplitPayload proposal => new ProposeSplitCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.WorkItemSplit, JsonSerializer.Serialize(new
                {
                    parent = proposal.ParentWorkItem,
                    callKey = proposal.CallKey,
                    items = splitItems.Select(item => new { workItemName = item.WorkItemName, depth = item.Depth, after = item.After }),
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                splitItems),
            ProposeRepairPayload repair => new ProposeRepairCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.WorkItemRepair, RepairEvent(repair, repairItem!, visible!)),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                repairItem!),
            AskQuestionPayload asked => AskCommitFor(command, record, visible!, asked),
            RunCommandPayload runCmd => new RunCommandCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.CommandRunRequested, JsonSerializer.Serialize(new
                {
                    workItemName = runCmd.WorkItemName,
                    commandName = runCmd.CommandName,
                    callKey = runCmd.CallKey,
                    parameters = runCmd.Parameters ?? new Dictionary<string, string>(),
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                runCmd.CallKey is null ? null : new CapabilityCallJournal(runCmd.WorkItemName, BuiltInTools.RunCommand, AdmissionActions.CommandRun, runCmd.CallKey)),
            BeginCommandRunPayload starting => new InvokeCapabilityCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.CommandRunStarted, JsonSerializer.Serialize(new { workItemName = starting.WorkItemName, callKey = starting.CallKey })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new CapabilityCallJournal(starting.WorkItemName, BuiltInTools.RunCommand, AdmissionActions.CommandRun, BuiltInTools.StartedKey(starting.CallKey), 102, "started")),
            CompleteCommandRunPayload ended => new CompleteCapabilityInvocationCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.CommandRunCompleted, JsonSerializer.Serialize(new
                {
                    workItemName = ended.WorkItemName,
                    callKey = ended.CallKey,
                    outcome = ended.Outcome,
                    exitCode = ended.ExitCode,
                    durationMs = ended.DurationMs,
                    output = ended.Output,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                ended.WorkItemName,
                BuiltInTools.RunCommand,
                ended.CallKey,
                CommandRunStatus(ended.Outcome),
                CommandRunAnswer(ended)),
            AnswerQuestionPayload answered => new AnswerQuestionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                // The answer is kept in state, not in the event: the stream is read more widely than the role (ADR-0056, decision 14).
                EventFor(command, EventTypes.QuestionAnswered, JsonSerializer.Serialize(new
                {
                    questionId = answered.QuestionId,
                    workItem = visible!.QuestionNamed(answered.QuestionId)!.WorkItemName,
                    answerer = command.Issuer!.Id.Value,
                    answerChars = answered.Answer.Length,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                answered.QuestionId,
                answered.Answer,
                command.Issuer!.Id.Value),
            RecordToolAnswerPayload answer => new InvokeCapabilityCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ToolAnswerRecorded, JsonSerializer.Serialize(new
                {
                    workItemName = answer.WorkItemName,
                    tool = answer.Tool,
                    callKey = answer.CallKey,
                    status = answer.Status,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new CapabilityCallJournal(answer.WorkItemName, answer.Tool, BuiltInTools.AnswersByRecord(answer.Tool) ? "none" : CapabilityEffects.NotSent,
                    answer.CallKey, answer.Status, answer.Body)),
            SetTimerPayload timer => new SetTimerCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.TimerSet, JsonSerializer.Serialize(new { timerName = timer.TimerName, purpose = timer.Purpose, dueAt = Stored(timer.DueAt) })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new DurableTimer(timer.TimerName, timer.Purpose, Stored(timer.DueAt))),
            CancelTimerPayload timer => new EndTimerCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.TimerCancelled, JsonSerializer.Serialize(new { timerName = timer.TimerName })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                timer.TimerName,
                TimerStatus.Cancelled),
            FireTimerPayload fire => Fire(command, record, visible!, visible!.TimerNamed(fire.TimerName)!),
            RecordArtifactIntegrityFailurePayload integrity => new RecordArtifactIntegrityFailureCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ArtifactIntegrityFailed, JsonSerializer.Serialize(new
                {
                    workItemName = integrity.WorkItemName,
                    version = integrity.Version,
                    expectedHash = integrity.ExpectedHash,
                    observedHash = integrity.ObservedHash,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision.")),
            DefineSpacePayload define => new DefineSpaceCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.SpaceDefined, JsonSerializer.Serialize(new { spaceName = define.SpaceName, pattern = define.Pattern, members = define.Members })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new SpaceDefinition(define.SpaceName, define.Pattern, define.Members)),
            PostInteractionPayload posted => new PostInteractionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.SpaceInteractionPosted, JsonSerializer.Serialize(new { spaceName = posted.SpaceName, sender = posted.Sender, recipient = posted.Recipient, kind = posted.Kind, content = posted.Content })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new Interaction(posted.SpaceName, 0, posted.Sender, posted.Recipient, posted.Kind, posted.Content, posted.Artifact)),
            RecordModelCallFailurePayload failed => new RecordModelCallFailureCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ModelCallFailed, JsonSerializer.Serialize(new
                {
                    workItemName = failed.WorkItemName,
                    offeringId = failed.OfferingId,
                    attempt = failed.Attempt,
                    reason = failed.Reason,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                failed.WorkItemName,
                failed.Attempt,
                failed.Reason),
            BeginStepPayload step => new BeginStepCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.StepStarted, StepStartedEvent(step)),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new StepJournal(step.WorkItemName, step.StepNumber, Outcome: null, Inputs: step.Inputs, Agent: step.Agent)),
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
                EventFor(command, EventTypes.ArtifactPublished, ArtifactPublishedEvent(publish)),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new PublishedArtifact(publish.WorkItemName, publish.ArtifactType, publish.OfferingId, publish.Content, publish.Version, Format: publish.Format)),
            CompleteExecutionPayload => new ApplyTransitionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ExecutionCompleted, EndedEvent(visible!, reason: null)),
                ExecutionPhase.Completed,
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision.")),
            AllocatePayload allocate => new AllocationCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(
                    command,
                    allocate.OfferingId is null ? EventTypes.AllocationInfeasible : EventTypes.AllocationMade,
                    JsonSerializer.Serialize(new
                    {
                        workItemName = allocate.WorkItemName,
                        agentName = allocate.AgentName,
                        profile = allocate.Profile,
                        offeringId = allocate.OfferingId,
                        record = allocate.Explanation,
                    })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                allocate.OfferingId is null ? null : new WorkAllocation(allocate.WorkItemName, allocate.Profile, allocate.OfferingId)),
            RecordBudgetThresholdPayload => new BudgetThresholdCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.BudgetThresholdReached, JsonSerializer.Serialize(new { scope = "execution" })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision.")),
            SwitchAgentProfilePayload switched => new SwitchAgentProfileCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.AgentProfileSwitched, JsonSerializer.Serialize(new
                {
                    agentName = switched.AgentName,
                    profile = switched.Profile,
                })),
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
                new AgentProfileSelection(switched.AgentName, switched.Profile)),
            FailExecutionPayload fail => new ApplyTransitionCommit(
                command.Tenant,
                command.ExecutionId,
                record,
                EventFor(command, EventTypes.ExecutionFailed, EndedEvent(visible!, fail.Reason)),
                ExecutionPhase.Failed,
                command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision.")),
            _ => throw new InvalidOperationException("Envelope stage should have rejected this payload."),
        };

        var outcome = await _store.CommitAsync(epoch, request, cancellationToken).ConfigureAwait(false);
        return outcome.Kind switch
        {
            CommitOutcomeKind.Committed => Accepted(record, outcome.State, trace),
            CommitOutcomeKind.Duplicate => await FromRecordAsync(outcome.Record!, command.ExecutionId, cancellationToken).ConfigureAwait(false),
            CommitOutcomeKind.StaleEpoch => Stale(trace),
            CommitOutcomeKind.Conflict => await ConflictAtApplyAsync(command, trace, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unexpected commit outcome {outcome.Kind}."),
        };
    }

    /// <summary>The commit for a fired timer: its event, and the transition its purpose has.</summary>
    private EndTimerCommit Fire(CommandEnvelope command, IdempotencyRecord record, ExecutionState state, DurableTimer timer)
    {
        var question = timer.Purpose == TimerPurposes.QuestionExpiry
            ? state.QuestionNamed(timer.Name[Question.DeadlinePrefix.Length..]) ?? throw new InvalidOperationException("Question timer has no question.")
            : null;
        var expiry = timer.Purpose == TimerPurposes.ApprovalExpiry
            ? ExpireApproval(command, state.ApprovalNamed(timer.Name[ApprovalRequest.DeadlinePrefix.Length..])
                ?? throw new InvalidOperationException("Approval timer has no approval."))
            : null;
        return new EndTimerCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.TimerFired, JsonSerializer.Serialize(new { timerName = timer.Name, purpose = timer.Purpose, dueAt = timer.DueAt })),
            command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
            timer.Name,
            TimerStatus.Fired,
            timer.Purpose == TimerPurposes.Deadline
                ? new ExecutionEnding(ExecutionPhase.Failed, EventFor(command, EventTypes.ExecutionFailed, EndedEvent(state, DeadlineReason(timer))))
                : null,
            question is null ? null : new CapabilityCallJournal(question.WorkItemName, BuiltInTools.AskPerson, "none", question.CallKey, 408, "no answer"),
            expiry);
    }

    private ApprovalExpiry ExpireApproval(CommandEnvelope timerCommand, ApprovalRequest approval)
    {
        const string rule = "approval-expired";
        var reason = $"Approval '{approval.Id}' expired without a decision.";
        return new ApprovalExpiry(approval.Id,
            Remember(approval.Command, accepted: false, AdmissionStage.ApprovalRouting, rule, rule, reason),
            EventFor(timerCommand, EventTypes.CommandRejected, JsonSerializer.Serialize(new
            {
                approvalId = approval.Id,
                commandId = approval.Command.Id.Value,
                commandType = approval.Command.Type,
                stage = nameof(AdmissionStage.ApprovalRouting),
                rule,
                code = rule,
                reason,
            })));
    }

    /// <summary>Why an execution failed when <paramref name="timer"/>, a deadline, fired.</summary>
    public static string DeadlineReason(DurableTimer timer)
    {
        ArgumentNullException.ThrowIfNull(timer);
        return $"The execution passed its deadline of {timer.DueAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";
    }

    /// <summary>A due time as every store keeps it: UTC, in whole milliseconds.</summary>
    private static DateTimeOffset Stored(DateTimeOffset dueAt) =>
        DateTimeOffset.FromUnixTimeMilliseconds(dueAt.ToUnixTimeMilliseconds());

    private async Task<AdmissionResult?> EarlierAsync(CommandEnvelope command, CancellationToken cancellationToken)
    {
        if (!command.Tenant.IsPresent || string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            return null;
        }

        var existing = await _store.FindIdempotencyAsync(command.Tenant, command.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return null;

        if (existing.RejectionCode == "approval-required" && existing.ExecutionId.IsPresent
            && await _store.FindExecutionAsync(existing.ExecutionId, cancellationToken).ConfigureAwait(false) is { } state
            && state.Tenant == command.Tenant)
        {
            // A re-admission may itself request approval at a later stage. Follow its outcome without
            // reissuing a command or turning one approval into a grant for another stage.
            foreach (var approval in state.Approvals ?? [])
            {
                if (approval.Command.IdempotencyKey != existing.Key)
                    continue;

                if (await _store.FindIdempotencyAsync(command.Tenant, approval.ResolutionKey, cancellationToken).ConfigureAwait(false) is not { } resolution)
                    break;

                existing = resolution;
                if (existing.RejectionCode != "approval-required")
                    break;
            }
        }

        return await FromRecordAsync(existing, command.ExecutionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AdmissionResult> FromRecordAsync(IdempotencyRecord record, ExecutionId _, CancellationToken cancellationToken)
    {
        // Always load the original execution for this key, not the id on the replayed command —
        // a start that reuses the key with another execution id must still name the first one.
        ExecutionState? state = null;
        if (record.ExecutionId.IsPresent)
        {
            state = await _store.FindExecutionAsync(record.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (state is not null && state.Tenant != record.Tenant)
            {
                state = null;
            }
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
                if (start.Input is null || start.Input.Length > MaxExecutionInputChars)
                {
                    problem = new CheckProblem("input", $"Input is required and must not exceed {MaxExecutionInputChars} characters; it may be empty.");
                    return false;
                }

                if (start.Package is { } package && !IsPackageRef(package))
                {
                    problem = new CheckProblem(
                        "package", $"A package is named by 'sha256:' and 64 lowercase hex digits, with a version of 1 to {MaxNameLength} characters.");
                    return false;
                }

                return CheckText(start.ApplicationName, "application-name", "Application name", MaxNameLength, out problem)
                    && (start.Outcome is not { } outcome
                        || (CheckText(outcome.Name, "outcome-name", "Outcome name", MaxNameLength, out problem)
                            && CheckText(outcome.WorkItemName, "outcome-work-item", "The outcome's work item name", MaxNameLength, out problem)
                            && (outcome.Contract is null || CheckText(outcome.Contract, "outcome-contract", "The outcome's contract", MaxNameLength, out problem))
                            && TryCheckMaxRepairs(outcome, out problem)));
            case CommandTypes.CancelExecution when command.Payload is CancelExecutionPayload cancel:
                return CheckText(cancel.Reason, "reason", "Cancel reason", MaxReasonLength, out problem);
            case CommandTypes.BeginModelCall when command.Payload is BeginModelCallPayload begin:
                if (begin.Turn < 1)
                {
                    problem = new CheckProblem("turn", "A model call turn is counted from 1.");
                    return false;
                }

                if (begin.ReserveUsd is < 0)
                {
                    problem = new CheckProblem("reservation", "A cost reservation cannot be negative.");
                    return false;
                }

                if (begin.ReserveTokens is < 0)
                {
                    problem = new CheckProblem("reservation", "A token reservation cannot be negative.");
                    return false;
                }

                return CheckText(begin.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(begin.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(begin.IdempotencyKey, "idempotency-key", "Model call idempotency key", MaxIdempotencyKeyLength, out problem);
            case CommandTypes.CompleteModelCall when command.Payload is CompleteModelCallPayload done:
                if (done.ActualUsd is < 0)
                {
                    problem = new CheckProblem("actual-cost", "An actual cost cannot be negative.");
                    return false;
                }

                if (done.ActualTokens is < 0)
                {
                    problem = new CheckProblem("actual-tokens", "Token usage cannot be negative.");
                    return false;
                }

                return CheckText(done.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(done.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(done.Content, "content", "Model response", MaxPayloadChars, out problem)
                    && CheckToolRequests(done.ToolRequests, out problem);
            case CommandTypes.RecordModelCallFailure when command.Payload is RecordModelCallFailurePayload failed:
                if (failed.Attempt < 1)
                {
                    problem = new CheckProblem("attempt", "A failed attempt is counted from 1.");
                    return false;
                }

                return CheckText(failed.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(failed.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(failed.Reason, "reason", "Failure reason", MaxReasonLength, out problem);
            case CommandTypes.Delegate when command.Payload is DelegatePayload delegation:
                return TryCheckDelegationShape(delegation, out problem);
            case CommandTypes.AcceptDelegation when command.Payload is AcceptDelegationPayload acceptance:
                return CheckText(acceptance.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem);
            case CommandTypes.RecordExternalDelegation when command.Payload is RecordExternalDelegationPayload recorded:
                if (!CheckText(recorded.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem))
                {
                    return false;
                }

                if (!Enum.TryParse<ExternalDelegationStatus>(recorded.Status, ignoreCase: false, out var status)
                    || status == ExternalDelegationStatus.Requested || !Enum.IsDefined(status))
                {
                    problem = new CheckProblem("external-status", "The status is one of Sending, Running, Completed, Failed or Held.");
                    return false;
                }

                if (recorded.TaskId is not null && !CheckText(recorded.TaskId, "task-id", "Task id", MaxNameLength, out problem))
                {
                    return false;
                }

                if (recorded.TaskState is not null && !CheckText(recorded.TaskState, "task-state", "Task state", MaxNameLength, out problem))
                {
                    return false;
                }

                if (recorded.Reason is not null && !CheckText(recorded.Reason, "reason", "Reason", MaxReasonLength, out problem))
                {
                    return false;
                }

                if (status is ExternalDelegationStatus.Failed or ExternalDelegationStatus.Held && recorded.Reason is null)
                {
                    problem = new CheckProblem("reason", "A failed or held delegation records why.");
                    return false;
                }

                return true;
            case CommandTypes.DelegateExternal when command.Payload is DelegateExternalPayload external:
                if (!CheckText(external.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    || !CheckText(external.Agent, "external-agent", "External agent", MaxNameLength, out problem))
                {
                    return false;
                }

                if (!IsSha256(external.ObservedCardHash))
                {
                    problem = new CheckProblem("card-hash", "The observed Agent Card hash is 'sha256:' and 64 lowercase hex digits.");
                    return false;
                }

                return true;
            case CommandTypes.ProposeSplit when command.Payload is ProposeSplitPayload proposal:
                return CheckText(proposal.ParentWorkItem, "work-item-name", "Parent work item", MaxNameLength, out problem)
                    && TryCheckSplitShape(proposal, out problem);
            case CommandTypes.ProposeRepair when command.Payload is ProposeRepairPayload repair:
                return TryCheckRepairShape(repair, out problem);
            case CommandTypes.RecordToolAnswer when command.Payload is RecordToolAnswerPayload answered:
                if (answered.Status is < 100 or > 599)
                {
                    problem = new CheckProblem("status", "A tool answer's status is an HTTP status code.");
                    return false;
                }

                return CheckText(answered.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(answered.Tool, "tool", "Tool", MaxNameLength, out problem)
                    && CheckText(answered.CallKey, "call-key", "Call key", MaxIdempotencyKeyLength, out problem)
                    && CheckText(answered.Body, "body", "Answer body", MaxPayloadChars, out problem);
            case CommandTypes.AskQuestion when command.Payload is AskQuestionPayload asked:
                return CheckText(asked.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(asked.CallKey, "call-key", "Call key", MaxIdempotencyKeyLength, out problem)
                    && CheckText(asked.Question, "question", "Question", MaxQuestionChars, out problem)
                    && TryCheckChoices(asked.Choices, out problem);
            case CommandTypes.AnswerQuestion when command.Payload is AnswerQuestionPayload answer:
                return CheckText(answer.QuestionId, "question-id", "Question id", MaxNameLength, out problem)
                    && CheckText(answer.Answer, "answer", "Answer", MaxAnswerChars, out problem);
            case CommandTypes.DecideApproval when command.Payload is DecideApprovalPayload decide:
                return CheckText(decide.ApprovalId, "approval-id", "Approval id", MaxNameLength, out problem)
                    && (decide.Reason is null || CheckText(decide.Reason, "reason", "Reason", MaxReasonLength, out problem));
            case CommandTypes.RunCommand when command.Payload is RunCommandPayload runCmd:
                if (!CheckText(runCmd.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    || !CheckText(runCmd.CommandName, "command-name", "Command name", MaxNameLength, out problem))
                {
                    return false;
                }
                if (runCmd.CallKey is not null && !CheckText(runCmd.CallKey, "call-key", "Call key", MaxIdempotencyKeyLength, out problem))
                {
                    return false;
                }
                if (runCmd.Parameters is not null)
                {
                    foreach (var (paramKey, paramValue) in runCmd.Parameters)
                    {
                        if (!CheckText(paramKey, "parameter-name", "Parameter name", MaxNameLength, out problem))
                            return false;
                        if (paramValue is null || paramValue.Length > MaxPayloadChars)
                        {
                            problem = new CheckProblem("parameter-value", $"Parameter '{paramKey}' value must be non-null and at most {MaxPayloadChars} characters.");
                            return false;
                        }
                    }
                }
                return true;
            case CommandTypes.BeginCommandRun when command.Payload is BeginCommandRunPayload starting:
                return CheckText(starting.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(starting.CallKey, "call-key", "Call key", MaxIdempotencyKeyLength, out problem);
            case CommandTypes.CompleteCommandRun when command.Payload is CompleteCommandRunPayload ended:
                if (!CommandRunOutcomes.IsKnown(ended.Outcome) || ended.DurationMs < 0
                    || (ended.Outcome == CommandRunOutcomes.Exited) != ended.ExitCode.HasValue)
                {
                    problem = new CheckProblem("command-outcome", "A command's result has a known outcome and a duration, and an exit code only when the program ended by itself.");
                    return false;
                }

                if (ended.Output is null || ended.Output.Length > MaxCommandOutputChars)
                {
                    problem = new CheckProblem("command-output", $"A command's recorded output is at most {MaxCommandOutputChars} characters.");
                    return false;
                }

                return CheckText(ended.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(ended.CallKey, "call-key", "Call key", MaxIdempotencyKeyLength, out problem);
            case CommandTypes.RecordArtifactIntegrityFailure when command.Payload is RecordArtifactIntegrityFailurePayload integrity:
                if (integrity.Version < 1)
                {
                    problem = new CheckProblem("version", "A version is counted from 1.");
                    return false;
                }

                return CheckText(integrity.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem);
            case CommandTypes.RecordQualityVerdict when command.Payload is RecordQualityVerdictPayload verdict:
                if (verdict.Draft < 1)
                {
                    problem = new CheckProblem("draft", "A draft is counted from 1.");
                    return false;
                }

                if (!QualityOutcomes.IsKnown(verdict.Outcome))
                {
                    problem = new CheckProblem("outcome", "An outcome is Passed, Failed or Inconclusive.");
                    return false;
                }

                if (verdict.Score is < 0m or > 1m || verdict.Confidence is < 0m or > 1m)
                {
                    problem = new CheckProblem("score", "A score and a confidence lie between 0 and 1.");
                    return false;
                }

                return CheckText(verdict.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(verdict.Criterion, "criterion", "Criterion", MaxNameLength, out problem)
                    && (verdict.Rationale is null || CheckText(verdict.Rationale, "rationale", "Rationale", MaxReasonLength, out problem));
            case CommandTypes.RecordGateVerdict when command.Payload is RecordGateVerdictPayload gate:
                if (gate.Draft < 1)
                {
                    problem = new CheckProblem("draft", "A draft is counted from 1.");
                    return false;
                }

                if (!QualityOutcomes.IsKnown(gate.Outcome))
                {
                    problem = new CheckProblem("outcome", "An outcome is Passed, Failed or Inconclusive.");
                    return false;
                }

                return CheckText(gate.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(gate.Contract, "contract", "Contract", MaxNameLength, out problem);
            case CommandTypes.RecordOutcomeVerdict when command.Payload is RecordOutcomeVerdictPayload decided:
                if (decided.Artifact is null || decided.Artifact.Version < 1 || string.IsNullOrWhiteSpace(decided.Artifact.ContentHash))
                {
                    problem = new CheckProblem("artifact-reference", "A verdict on an outcome names an artifact version, counted from 1, and its hash.");
                    return false;
                }

                if (!QualityOutcomes.IsKnown(decided.Outcome))
                {
                    problem = new CheckProblem("outcome", "An outcome is Passed, Failed or Inconclusive.");
                    return false;
                }

                return TryCheckOutcomeResults(decided, out problem)
                    && CheckText(decided.Artifact.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(decided.Contract, "contract", "Contract", MaxNameLength, out problem);
            case CommandTypes.DefineSpace when command.Payload is DefineSpacePayload define:
                if (define.Pattern != "directed")
                {
                    problem = new CheckProblem("pattern", "Only the directed pattern is supported.");
                    return false;
                }

                if (define.Members.Count == 0 || define.Members.Distinct(StringComparer.Ordinal).Count() != define.Members.Count)
                {
                    problem = new CheckProblem("members", "A space needs members, each named once.");
                    return false;
                }

                foreach (var member in define.Members)
                {
                    if (string.IsNullOrWhiteSpace(member))
                    {
                        problem = new CheckProblem("members", "A member needs a name.");
                        return false;
                    }
                }

                return CheckText(define.SpaceName, "space-name", "Space name", MaxNameLength, out problem);
            case CommandTypes.PostInteraction when command.Payload is PostInteractionPayload posted:
                if (posted.Kind != "message")
                {
                    problem = new CheckProblem("kind", "Only messages are supported in this step.");
                    return false;
                }

                if (posted.Content.Length > MaxInteractionChars)
                {
                    problem = new CheckProblem("interaction-too-large", $"An interaction may be at most {MaxInteractionChars} characters; attach a larger output as an artifact.");
                    return false;
                }

                if (posted.Sender == posted.Recipient)
                {
                    problem = new CheckProblem("self-message", "An agent does not message itself.");
                    return false;
                }

                return CheckText(posted.SpaceName, "space-name", "Space name", MaxNameLength, out problem)
                    && CheckText(posted.Sender, "sender", "Sender", MaxNameLength, out problem)
                    && CheckText(posted.Recipient, "recipient", "Recipient", MaxNameLength, out problem)
                    && CheckText(posted.Content, "content", "Interaction", MaxPayloadChars, out problem);
            case CommandTypes.InvokeCapability when command.Payload is InvokeCapabilityPayload invoke:
                if (!CapabilityEffects.All.Contains(invoke.EffectClass))
                {
                    problem = new CheckProblem("effect-class", $"'{invoke.EffectClass}' is not an effect class.");
                    return false;
                }

                if (invoke.ArgumentsJson is not null && !ToolArguments.TryRead(invoke.ArgumentsJson, out _, out var unreadable))
                {
                    problem = new CheckProblem("arguments", unreadable);
                    return false;
                }

                return CheckText(invoke.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(invoke.Capability, "capability", "Capability name", MaxNameLength, out problem)
                    && CheckText(invoke.IdempotencyKey, "idempotency-key", "Capability call idempotency key", MaxIdempotencyKeyLength, out problem);
            case CommandTypes.BeginCapabilityInvocation when command.Payload is BeginCapabilityInvocationPayload sending:
                return CheckText(sending.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(sending.IdempotencyKey, "idempotency-key", "Capability call idempotency key", MaxIdempotencyKeyLength, out problem);
            case CommandTypes.CompleteCapabilityInvocation when command.Payload is CompleteCapabilityInvocationPayload answer:
                if (answer.Status is < 100 or > 599)
                {
                    problem = new CheckProblem("status", "A tool's status must be an HTTP status code.");
                    return false;
                }

                return CheckText(answer.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(answer.Capability, "capability", "Capability name", MaxNameLength, out problem)
                    && CheckText(answer.IdempotencyKey, "idempotency-key", "Capability call idempotency key", MaxIdempotencyKeyLength, out problem)
                    && CheckText(answer.Body, "body", "Tool response", MaxPayloadChars, out problem);
            case CommandTypes.BeginStep when command.Payload is BeginStepPayload begin:
                if (begin.StepNumber != 1)
                {
                    problem = new CheckProblem("step-number", "This slice records only step 1.");
                    return false;
                }

                return CheckText(begin.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem);
            case CommandTypes.CompleteStep when command.Payload is CompleteStepPayload complete:
                return CheckText(complete.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem);
            case CommandTypes.CompleteExecution when command.Payload is CompleteExecutionPayload:
                problem = default;
                return true;
            case CommandTypes.FailExecution when command.Payload is FailExecutionPayload fail:
                return CheckText(fail.Reason, "reason", "Failure reason", MaxReasonLength, out problem);
            case CommandTypes.SetTimer when command.Payload is SetTimerPayload timer:
                if (timer.Purpose is TimerPurposes.QuestionExpiry or TimerPurposes.ApprovalExpiry)
                {
                    problem = new CheckProblem("timer-reserved", "Only a human request sets its own deadline.");
                    return false;
                }

                if (!TimerPurposes.IsKnown(timer.Purpose))
                {
                    problem = new CheckProblem("timer-purpose", "A timer's purpose must be one the kernel has a transition for.");
                    return false;
                }

                return CheckText(timer.TimerName, "timer-name", "Timer name", MaxNameLength, out problem);
            case CommandTypes.CancelTimer when command.Payload is CancelTimerPayload timer:
                return CheckText(timer.TimerName, "timer-name", "Timer name", MaxNameLength, out problem);
            case CommandTypes.FireTimer when command.Payload is FireTimerPayload timer:
                return CheckText(timer.TimerName, "timer-name", "Timer name", MaxNameLength, out problem);
            case CommandTypes.RecordBudgetThreshold when command.Payload is RecordBudgetThresholdPayload:
                problem = default;
                return true;
            case CommandTypes.SwitchAgentProfile when command.Payload is SwitchAgentProfilePayload switched:
                return CheckText(switched.AgentName, "agent-name", "Agent name", MaxNameLength, out problem)
                    && CheckText(switched.Profile, "profile", "Profile", MaxNameLength, out problem);
            case CommandTypes.Allocate when command.Payload is AllocatePayload allocate:
                return CheckText(allocate.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(allocate.AgentName, "agent-name", "Agent name", MaxNameLength, out problem)
                    && (allocate.Profile is null || CheckText(allocate.Profile, "profile", "Profile", MaxNameLength, out problem))
                    && (allocate.OfferingId is null || CheckText(allocate.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem))
                    && CheckText(allocate.Explanation, "explanation", "Allocation record", MaxPayloadChars, out problem);
            case CommandTypes.PublishArtifact when command.Payload is PublishArtifactPayload publish:
                if (publish.Format is not (null or ArtifactFormats.Json))
                {
                    problem = new CheckProblem("format", "An artifact's format is 'json', or left out for text.");
                    return false;
                }

                return CheckText(publish.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
                    && CheckText(publish.ArtifactType, "artifact-type", "Artifact type", MaxNameLength, out problem)
                    && CheckText(publish.OfferingId, "offering-id", "Offering id", MaxNameLength, out problem)
                    && CheckText(publish.Content, "content", "Artifact content", MaxPayloadChars, out problem);
            case CommandTypes.SetTimer:
            case CommandTypes.CancelTimer:
            case CommandTypes.FireTimer:
            case CommandTypes.StartExecution:
            case CommandTypes.CancelExecution:
            case CommandTypes.BeginModelCall:
            case CommandTypes.CompleteModelCall:
            case CommandTypes.RecordModelCallFailure:
            case CommandTypes.BeginStep:
            case CommandTypes.CompleteStep:
            case CommandTypes.PublishArtifact:
            case CommandTypes.CompleteExecution:
            case CommandTypes.FailExecution:
            case CommandTypes.RecordBudgetThreshold:
            case CommandTypes.SwitchAgentProfile:
            case CommandTypes.RecordQualityVerdict:
            case CommandTypes.RecordGateVerdict:
            case CommandTypes.RecordOutcomeVerdict:
            case CommandTypes.DefineSpace:
            case CommandTypes.PostInteraction:
            case CommandTypes.InvokeCapability:
            case CommandTypes.BeginCapabilityInvocation:
            case CommandTypes.CompleteCapabilityInvocation:
            case CommandTypes.Allocate:
            case CommandTypes.RecordArtifactIntegrityFailure:
            case CommandTypes.ProposeSplit:
            case CommandTypes.ProposeRepair:
            case CommandTypes.Delegate:
            case CommandTypes.AcceptDelegation:
            case CommandTypes.DelegateExternal:
            case CommandTypes.RecordExternalDelegation:
            case CommandTypes.RecordToolAnswer:
            case CommandTypes.AskQuestion:
            case CommandTypes.AnswerQuestion:
            case CommandTypes.DecideApproval:
            case CommandTypes.RunCommand:
            case CommandTypes.BeginCommandRun:
            case CommandTypes.CompleteCommandRun:
                problem = new CheckProblem("payload-type-mismatch", "Payload does not match the command type.");
                return false;
            default:
                problem = new CheckProblem("unknown-command-type", $"Command type '{command.Type}' is not known.");
                return false;
        }
    }

    /// <summary>The shape of a split, before any state is read (ADR-0043 decisions 5 and 6).</summary>
    private static bool TryCheckSplitShape(ProposeSplitPayload split, out CheckProblem problem)
    {
        problem = default;
        if (split.Items is not { Count: > 0 })
        {
            problem = new CheckProblem("split-empty", "A split needs at least one item.");
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in split.Items)
        {
            if (!CheckText(item.Name, "split-item-name", "Split item name", MaxNameLength, out problem)
                || !CheckText(item.Instruction, "split-item-instruction", "Split item instruction", MaxPayloadChars, out problem))
            {
                return false;
            }

            if (item.Name.Contains('/', StringComparison.Ordinal))
            {
                problem = new CheckProblem("split-item-name", "A split item's name may not contain '/'.");
                return false;
            }

            if (SplitWorkItem.NameOf(split.ParentWorkItem, item.Name).Length > MaxNameLength)
            {
                problem = new CheckProblem("field-too-long", $"A split item's full name exceeds {MaxNameLength} characters.");
                return false;
            }

            if (!names.Add(item.Name))
            {
                problem = new CheckProblem("split-duplicate", $"The split names '{item.Name}' twice.");
                return false;
            }
        }

        foreach (var item in split.Items)
        {
            var unknown = (item.After ?? []).FirstOrDefault(name => name == item.Name || !names.Contains(name));
            if (unknown is not null)
            {
                problem = new CheckProblem("split-unknown-dependency", $"'{item.Name}' may wait only for other items of the same split, not '{unknown}'.");
                return false;
            }
        }

        if (SplitOrder(split.Items.Select(item => (item.Name, (IReadOnlyList<string>)(item.After ?? []))).ToArray()) is null)
        {
            problem = new CheckProblem("split-cycle", "The split's items wait for each other in a cycle.");
            return false;
        }

        return true;
    }

    /// <summary>The items' names in an order where each comes after the items it waits for, or null when they form a cycle.</summary>
    public static IReadOnlyList<string>? SplitOrder(IReadOnlyList<(string Name, IReadOnlyList<string> After)> items)
    {
        var order = new List<string>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        while (order.Count < items.Count)
        {
            var next = items.FirstOrDefault(item => !placed.Contains(item.Name) && item.After.All(placed.Contains));
            if (next.Name is null)
            {
                return null;
            }

            order.Add(next.Name);
            placed.Add(next.Name);
        }

        return order;
    }

    /// <summary>
    /// State rules for a split (ADR-0043 decisions 2 and 5): the execution runs, the parent's step is open, the issuer is the
    /// agent that step runs for, and no new name is already in use.
    /// </summary>
    private static bool TryCheckSplit(CommandEnvelope command, ExecutionState? visible, ProposeSplitPayload split, out CheckProblem problem)
    {
        problem = default;
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        var parent = visible!.Steps.FirstOrDefault(step => step.WorkItemName == split.ParentWorkItem);
        if (parent is null || parent.Outcome is not null)
        {
            problem = new CheckProblem("parent-not-open", "A split needs its parent's step to be open.");
            return false;
        }

        if (parent.Agent is null || parent.Agent != command.Issuer!.Id.Value)
        {
            problem = new CheckProblem("split-not-assignee", "Only the agent working on a work item may split it.");
            return false;
        }

        var taken = split.Items.Select(item => SplitWorkItem.NameOf(split.ParentWorkItem, item.Name)).FirstOrDefault(name => NameInUse(visible, name));
        if (taken is not null)
        {
            problem = new CheckProblem("split-name-taken", $"The execution already has a work item named '{taken}'.");
            return false;
        }

        return true;
    }

    private static bool NameInUse(ExecutionState state, string name) =>
        state.Steps.Any(step => step.WorkItemName == name)
        || (state.SplitItems ?? []).Any(item => item.WorkItemName == name)
        || state.RepairNamed(name) is not null
        || state.Artifacts.Any(artifact => artifact.WorkItemName == name)
        || state.ModelCalls.Any(call => call.WorkItemName == name);

    /// <summary>The split size limits in this deployment's catalog (ADR-0043 decision 10).</summary>
    private bool TryCheckSplitLimits(ProposeSplitPayload split, ExecutionState visible, out CheckProblem problem)
    {
        problem = default;
        var limits = _catalog.Splits;
        if (split.Items.Count > limits.MaxItemsPerSplit)
        {
            problem = new CheckProblem("split-limit", $"A split may create at most {limits.MaxItemsPerSplit} items.");
            return false;
        }

        if ((visible.SplitItems?.Count ?? 0) + split.Items.Count > limits.MaxItemsPerExecution)
        {
            problem = new CheckProblem("split-limit", $"An execution may hold at most {limits.MaxItemsPerExecution} split items.");
            return false;
        }

        return true;
    }

    /// <summary>The split's items as the kernel records them: full names, depth one below the parent, and the proposer as agent.</summary>
    private static IReadOnlyList<SplitWorkItem> SplitItemsFor(CommandEnvelope command, ProposeSplitPayload split, ExecutionState? visible)
    {
        var depth = (visible?.DepthOf(split.ParentWorkItem) ?? 0) + 1;
        return split.Items.Select(item => new SplitWorkItem(
            SplitWorkItem.NameOf(split.ParentWorkItem, item.Name),
            split.ParentWorkItem,
            depth,
            command.Issuer!.Id.Value,
            item.Instruction,
            (item.After ?? []).Select(name => SplitWorkItem.NameOf(split.ParentWorkItem, name)).ToArray())).ToArray();
    }

    /// <summary>
    /// State rules for a recorded tool answer (ADR-0043 decision 9): a built-in tool whose effect is an admitted command, for an open step,
    /// and once per call. For any other tool, only an error for a call that was never admitted, so no one can invent an answer for a call
    /// that was not made (ADR-0064, point 7). <see cref="IsStillForAPersonAsync"/> is the rule for one that asked for an approval.
    /// </summary>
    private static bool TryCheckToolAnswer(CommandEnvelope command, ExecutionState? visible, RecordToolAnswerPayload answer, out CheckProblem problem)
    {
        problem = default;
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (!BuiltInTools.AnswersByRecord(answer.Tool) && answer.Status < 400)
        {
            problem = new CheckProblem("tool-not-recorded", "Without an admitted call, only the refusal of a tool is recorded, never a result.");
            return false;
        }

        if (!visible!.Steps.Any(step => step.WorkItemName == answer.WorkItemName && step.Outcome is null))
        {
            problem = new CheckProblem("step-not-open", "A tool answer belongs to an open step.");
            return false;
        }

        if (visible.CapabilityCallOf(answer.WorkItemName, answer.CallKey) is not null)
        {
            problem = new CheckProblem("tool-answer-exists", "This tool call already has a recorded answer.");
            return false;
        }

        // A question owns this call key: only its real answer, or the kernel's timeout, can finish it.
        if (visible.QuestionOf(answer.WorkItemName, answer.CallKey) is { } question
            && (!question.IsAnswered || answer.Tool != BuiltInTools.AskPerson))
        {
            problem = new CheckProblem("question-open", "The question this tool call asked has no answer yet.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Whether a tool call still waits for a person, or was approved, so that the runtime may not answer it itself. The exception is an
    /// approved call that was refused when it was checked again: nothing will ever send it (ADR-0064, point 7). The newest request counts,
    /// because one approval can lead to a second one at the policy stage.
    /// </summary>
    private async Task<bool> IsStillForAPersonAsync(ExecutionState state, RecordToolAnswerPayload answer, CancellationToken cancellationToken) =>
        (state.Approvals ?? []).LastOrDefault(approval => approval.Command.Payload is InvokeCapabilityPayload parked
            && parked.WorkItemName == answer.WorkItemName && parked.IdempotencyKey == answer.CallKey) switch
        {
            { Status: ApprovalStatus.Pending } => true,
            { Status: ApprovalStatus.Approved } approved =>
                await _store.FindIdempotencyAsync(state.Tenant, approved.ResolutionKey, cancellationToken).ConfigureAwait(false) is not { Accepted: false, RejectionCode: not "approval-required" },
            _ => false,
        };

    private static bool TryCheckChoices(IReadOnlyList<string>? choices, out CheckProblem problem)
    {
        problem = default;
        if (choices is null)
        {
            return true;
        }

        if (choices.Count > MaxChoices)
        {
            problem = new CheckProblem("choices", $"A question offers at most {MaxChoices} choices.");
            return false;
        }

        foreach (var choice in choices)
        {
            if (!CheckText(choice, "choices", "A choice", MaxChoiceChars, out problem))
            {
                return false;
            }
        }

        if (choices.Distinct(StringComparer.Ordinal).Count() != choices.Count)
        {
            problem = new CheckProblem("choices", "A question's choices are all different.");
            return false;
        }

        return true;
    }

    /// <summary>An agent asks only from the open step of a work item it is working on, once per tool call (ADR-0056, decision 9).</summary>
    private static bool TryCheckAsk(CommandEnvelope command, ExecutionState? visible, AskQuestionPayload asked, out CheckProblem problem)
    {
        problem = default;
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        var step = visible!.Steps.FirstOrDefault(journal => journal.WorkItemName == asked.WorkItemName && journal.Outcome is null);
        if (step is null)
        {
            problem = new CheckProblem("step-not-open", "A question is asked from an open step.");
            return false;
        }

        if (step.Agent is null || step.Agent != command.Issuer!.Id.Value)
        {
            problem = new CheckProblem("ask-not-assignee", "Only the agent working on a work item may ask from it.");
            return false;
        }

        if (visible.QuestionOf(asked.WorkItemName, asked.CallKey) is not null || visible.CapabilityCallOf(asked.WorkItemName, asked.CallKey) is not null)
        {
            problem = new CheckProblem("question-exists", "This tool call already asked its question or has an answer.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Only decisions in this parked command's chain can satisfy the current stage and role. A later policy approval
    /// can carry an earlier autonomy decision forward but cannot borrow a decision from another submission.
    /// </summary>
    private static bool IsApprovalSatisfied(ExecutionState? state, ApprovalRequest? satisfied, AdmissionStage stage, string role, CommandEnvelope command)
    {
        if (state?.Approvals is not { } approvals || satisfied is null)
            return false;

        var hash = ApprovalHash.Of(command);
        for (var index = approvals.Count - 1; index >= 0; index--)
        {
            var approval = approvals[index];
            if (approval.Id != satisfied.Id)
                continue;
            if (approval.Status != ApprovalStatus.Approved || approval.CommandHash != hash)
                return false;
            if (approval.Stage == stage.ToString() && approval.Role == role)
                return true;

            var parent = approvals.Take(index).LastOrDefault(prior => prior.ResolutionKey == approval.Command.IdempotencyKey);
            if (parent is null)
                return false;
            satisfied = parent;
        }

        return false;
    }

    /// <summary>
    /// Parks a command awaiting a person's approval and emits <c>Approval.Requested</c> in one commit (ADR-0056, decision 1).
    /// Nothing in the command takes effect and nothing is reserved from any budget.
    /// </summary>
    private async Task<AdmissionResult> ParkForApprovalAsync(
        long epoch,
        CommandEnvelope command,
        ExecutionState visible,
        AdmissionStage requestingStage,
        string rule,
        string role,
        TimeSpan timeout,
        List<StageTrace> trace,
        CancellationToken cancellationToken)
    {
        var hash = ApprovalHash.Of(command);
        var approvalId = "approval-" + ((visible.Approvals?.Count ?? 0) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var now = _clock.GetUtcNow();
        var deadline = Stored(now + (timeout > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue - now : timeout));
        var approval = new ApprovalRequest(approvalId, command, hash, requestingStage.ToString(), rule, role, ApprovalStatus.Pending, Deadline: deadline);
        trace.Add(new StageTrace(AdmissionStage.ApprovalRouting, rule, StageOutcome.Deferred));
        var message = $"Approval '{approvalId}' required from role '{role}' ({requestingStage}: {rule}).";
        var record = Remember(command, accepted: false, AdmissionStage.ApprovalRouting, rule, "approval-required", message);
        var commit = new ParkApprovalCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.ApprovalRequested, JsonSerializer.Serialize(new
            {
                approvalId,
                commandType = command.Type,
                commandHash = HashForReaders(command, hash),
                stage = requestingStage.ToString(),
                rule,
                role,
                deadline,
            })),
            visible.Revision,
            approval,
            new DurableTimer(approval.DeadlineTimerName, TimerPurposes.ApprovalExpiry, deadline));
        var outcome = await _store.CommitAsync(epoch, commit, cancellationToken).ConfigureAwait(false);
        return outcome.Kind switch
        {
            CommitOutcomeKind.Committed => new AdmissionResult(false, false, AdmissionStage.ApprovalRouting, rule, "approval-required", message, outcome.State, trace),
            CommitOutcomeKind.Duplicate => await FromRecordAsync(outcome.Record!, command.ExecutionId, cancellationToken).ConfigureAwait(false),
            CommitOutcomeKind.StaleEpoch => Stale(trace),
            CommitOutcomeKind.Conflict => await ConflictAtApplyAsync(command, trace, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unexpected commit outcome {outcome.Kind}."),
        };
    }

    /// <summary>
    /// The hash of a parked command for the event stream, which is read more widely than the approver's role. A tool call has none: a short
    /// argument, such as an amount, can be guessed from its hash (ADR-0064, point 6).
    /// </summary>
    private static string? HashForReaders(CommandEnvelope command, string hash) => command.Payload is InvokeCapabilityPayload ? null : hash;

    /// <summary>
    /// State rules for deciding a parked approval (ADR-0056, decision 3): an agent never decides, the execution runs, the
    /// approval exists and is pending, and the issuer holds the role the request names.
    /// </summary>
    private bool TryCheckDecideApproval(CommandEnvelope command, ExecutionState? visible, DecideApprovalPayload decide, out CheckProblem problem)
    {
        problem = default;
        if (command.Issuer!.Origin == CommandOrigin.Agent)
        {
            problem = new CheckProblem("approval-decide-by-agent", "An agent never decides an approval; a person does.");
            return false;
        }

        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.ApprovalNamed(decide.ApprovalId) is not { } approval
            || !_catalog.HoldsRole(command.Tenant, visible.ApplicationName, approval.Role, command.Issuer.Id))
        {
            problem = new CheckProblem("approval-not-decidable", "There is no approval with this id that the issuer may decide.");
            return false;
        }

        if (!approval.IsPending)
        {
            problem = approval.Status == ApprovalStatus.Expired
                ? new CheckProblem("approval-expired", "This approval's deadline has passed.")
                : new CheckProblem("approval-decided", "This approval has already been decided; the first decision stands.");
            return false;
        }

        if (approval.Deadline <= _clock.GetUtcNow())
        {
            problem = new CheckProblem("approval-expired", "This approval's deadline has passed.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Commits <c>Approval.Decided</c>, then either refuses the parked command with <c>approval-refused</c> (ADR-0056, decision 5)
    /// or re-admits the stored command from stage 4 (Permission) for that command's hash only (ADR-0056, decision 4).
    /// </summary>
    private async Task<AdmissionResult> ApplyDecideApprovalAsync(
        long epoch,
        CommandEnvelope command,
        DecideApprovalPayload decide,
        List<StageTrace> trace,
        ExecutionState visible,
        CancellationToken cancellationToken)
    {
        var approval = visible.ApprovalNamed(decide.ApprovalId)!;
        var status = decide.Approved ? ApprovalStatus.Approved : ApprovalStatus.Refused;
        var record = Remember(command, accepted: true, AdmissionStage.Apply, "applied", rejectionCode: null, "Admitted.");
        var commit = new DecideApprovalCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.ApprovalDecided, JsonSerializer.Serialize(new
            {
                approvalId = approval.Id,
                approved = decide.Approved,
                decider = command.Issuer!.Id.Value,
                reason = decide.Reason,
                commandHash = HashForReaders(approval.Command, approval.CommandHash),
            })),
            command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
            approval.Id,
            status,
            command.Issuer.Id.Value,
            decide.Reason,
            Used: decide.Approved);

        var outcome = await _store.CommitAsync(epoch, commit, cancellationToken).ConfigureAwait(false);
        if (outcome.Kind == CommitOutcomeKind.Duplicate)
        {
            return await FromRecordAsync(outcome.Record!, command.ExecutionId, cancellationToken).ConfigureAwait(false);
        }

        if (outcome.Kind == CommitOutcomeKind.StaleEpoch)
        {
            return Stale(trace);
        }

        if (outcome.Kind == CommitOutcomeKind.Conflict)
        {
            return await ConflictAtApplyAsync(command, trace, cancellationToken).ConfigureAwait(false);
        }

        var afterDecision = outcome.State!;
        var finalState = await ResolveApprovalAsync(epoch, afterDecision, approval.Id, cancellationToken).ConfigureAwait(false);
        return Accepted(record, finalState, trace);
    }

    /// <summary>The workspace a declared command runs in, or null when the application does not declare the command (ADR-0058).</summary>
    public string? WorkspaceOf(string commandName) => _catalog.Command(commandName)?.Workspace;

    /// <summary>Whether an agent may ask for a tool, perhaps with an approval. Admission still decides each call (ADR-0064).</summary>
    public bool MayCall(PrincipalId agent, string toolName) => _catalog.MayCall(agent, toolName);

    /// <summary>Finishes a decision that committed before the host stopped. Re-read state and use the same result key as the deciding call.</summary>
    public async Task RecoverApprovalResolutionAsync(TenantId tenant, PendingApprovalResolution pending, CancellationToken cancellationToken = default)
    {
        var epoch = await _store.GetEpochAsync(cancellationToken).ConfigureAwait(false);
        if (await _store.FindExecutionAsync(pending.ExecutionId, cancellationToken).ConfigureAwait(false) is { } state && state.Tenant == tenant)
            await ResolveApprovalAsync(epoch, state, pending.ApprovalId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ExecutionState> ResolveApprovalAsync(long epoch, ExecutionState state, string approvalId, CancellationToken cancellationToken)
    {
        if (state.ApprovalNamed(approvalId) is not { Status: ApprovalStatus.Approved or ApprovalStatus.Refused } approval
            || await _store.FindIdempotencyAsync(state.Tenant, approval.ResolutionKey, cancellationToken).ConfigureAwait(false) is not null)
            return state;

        if (approval.Status == ApprovalStatus.Refused)
        {
            // ADR-0056 decision 5: refusing ends the parked command with CommandRejected, rule approval-refused, carrying the person's reason.
            var refusedCommand = approval.Command with
            {
                Id = new CommandId($"approval-refused-{approval.Id}"),
                IdempotencyKey = approval.ResolutionKey,
                ExpectedRevision = state.Revision,
            };
            var refusalReason = string.IsNullOrWhiteSpace(approval.Reason)
                ? $"Approval '{approval.Id}' was refused by '{approval.Decider}'."
                : approval.Reason;
            var refusedRecord = Remember(refusedCommand, accepted: false, AdmissionStage.ApprovalRouting, "approval-refused", "approval-refused", refusalReason);
            var rejected = await _store.CommitAsync(epoch, new RecordRejectionCommit(
                refusedCommand.Tenant,
                refusedCommand.ExecutionId,
                refusedRecord,
                EventFor(refusedCommand, EventTypes.CommandRejected, JsonSerializer.Serialize(new
                {
                    commandId = refusedCommand.Id.Value,
                    commandType = refusedCommand.Type,
                    stage = nameof(AdmissionStage.ApprovalRouting),
                    rule = "approval-refused",
                    code = "approval-refused",
                    reason = refusalReason,
                })),
                AppendToExecutionIfPresent: true), cancellationToken).ConfigureAwait(false);
            return rejected.State ?? state;
        }

        // ADR-0056 decision 4: approving re-admits the parked command from stage 4 (Permission), for that command's hash only.
        var resumedCommand = approval.Command with
        {
            Id = new CommandId($"approval-resumed-{approval.Id}"),
            IdempotencyKey = approval.ResolutionKey,
            ExpectedRevision = state.Revision,
        };
        var reAdmitted = await EvaluateFromPermissionAsync(epoch, resumedCommand, [], satisfiedApproval: approval, cancellationToken).ConfigureAwait(false);
        return reAdmitted.State ?? await _store.FindExecutionAsync(state.Id, cancellationToken).ConfigureAwait(false) ?? state;
    }

    /// <summary>
    /// A person holding the question's role answers it once (ADR-0056, decisions 10 and 14).
    /// An unknown question and a role not held are refused alike.
    /// </summary>
    private bool TryCheckAnswer(CommandEnvelope command, ExecutionState? visible, AnswerQuestionPayload answer, out CheckProblem problem)
    {
        problem = default;
        if (command.Issuer!.Origin == CommandOrigin.Agent)
        {
            problem = new CheckProblem("question-answer-by-agent", "An agent never answers a question; a person does.");
            return false;
        }

        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.QuestionNamed(answer.QuestionId) is not { } question
            || !_catalog.HoldsRole(command.Tenant, visible.ApplicationName, question.Role, command.Issuer.Id))
        {
            problem = new CheckProblem("question-not-answerable", "There is no question with this id that the issuer may answer.");
            return false;
        }

        if (question.IsAnswered)
        {
            problem = new CheckProblem("question-answered", "This question already has an answer; the first one stands.");
            return false;
        }

        if (visible.TimerNamed(question.DeadlineTimerName) is { Purpose: TimerPurposes.QuestionExpiry } deadline
            && (deadline.Status == TimerStatus.Fired || deadline.DueAt <= _clock.GetUtcNow()))
        {
            problem = new CheckProblem("question-expired", "This question's deadline has passed.");
            return false;
        }

        return true;
    }

    /// <summary>The common state rules: the execution exists, runs, and is at the expected revision.</summary>
    private static bool TryCheckRunning(CommandEnvelope command, ExecutionState? visible, out CheckProblem problem)
    {
        problem = default;
        if (visible is null)
        {
            problem = new CheckProblem("execution-missing", "Execution does not exist.");
            return false;
        }

        if (visible.Phase != ExecutionPhase.Running)
        {
            problem = new CheckProblem("phase-disallows", "Execution is not running.");
            return false;
        }

        if (command.ExpectedRevision is null)
        {
            problem = new CheckProblem("revision-required", "This command requires the expected revision.");
            return false;
        }

        if (command.ExpectedRevision != visible.Revision)
        {
            problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
            return false;
        }

        return true;
    }

    private static bool CheckToolRequests(IReadOnlyList<ModelToolRequest>? requests, out CheckProblem problem)
    {
        foreach (var request in requests ?? [])
        {
            if (string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.ArgumentsJson))
            {
                problem = new CheckProblem("tool-request", "A tool request needs an id, a name and arguments.");
                return false;
            }
        }

        problem = default;
        return true;
    }

    private static bool IsPackageRef(PackageRef package) =>
        package.Identity is { Length: 71 } identity
        && identity.StartsWith("sha256:", StringComparison.Ordinal)
        && identity.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0
        && !string.IsNullOrWhiteSpace(package.Version)
        && package.Version.Length <= MaxNameLength;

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

    private static bool TryCheckState(CommandEnvelope command, ExecutionState? row, ExecutionState? visible, out CheckProblem problem)
    {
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
            case BeginModelCallPayload begin when visible.ModelCallOf(begin.WorkItemName) is { } prior && begin.Turn <= prior.Turn:
                problem = new CheckProblem("model-call-exists", "This model call turn is already journaled.");
                return false;
            case BeginModelCallPayload begin when visible.ModelCallOf(begin.WorkItemName) is { Content: null } prior
                && !(prior.FailedAttempts > 0 && begin.Turn == prior.Turn + 1 && begin.OfferingId != prior.OfferingId):
                problem = new CheckProblem("model-call-open", "The previous model call has no recorded response yet.");
                return false;
            case BeginModelCallPayload begin when begin.FallbackFrom is not null
                && (visible.ModelCallOf(begin.WorkItemName) is not { Content: null, FailedAttempts: > 0 } failed
                    || failed.OfferingId != begin.FallbackFrom
                    || begin.Turn != failed.Turn + 1
                    || begin.OfferingId == begin.FallbackFrom):
                problem = new CheckProblem("fallback-invalid", "A fallback model call must follow a failed open call on a different offering.");
                return false;
            case BeginModelCallPayload begin when begin.Reads?.Any(read => visible.Interactions?.Any(interaction =>
                interaction.Space == read.Space && interaction.Sequence == read.Sequence && interaction.Recipient == command.Issuer.Id.Value) != true) == true:
                problem = new CheckProblem("read-mismatch", "A model call may read only messages addressed to its agent that exist in the space.");
                return false;
            case BeginModelCallPayload begin when begin.Inputs?.Any(input => !visible.Artifacts.Any(a => a.WorkItemName == input.WorkItemName
                && a.Version == input.Version && a.ContentHash == input.ContentHash)) == true:
                problem = new CheckProblem("input-mismatch", "A model call may read only artifact versions that are published with the stated hash.");
                return false;
            case BeginModelCallPayload begin when !visible.AcceptsTurn(begin.WorkItemName, begin.Turn):
                problem = new CheckProblem("turn-out-of-order", "Model call turns start at 1 and each follows the answered turn before it.");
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
            case CompleteModelCallPayload done when visible.ModelCallOf(done.WorkItemName) is null:
                problem = new CheckProblem("model-call-missing", "This work item has no model call to complete.");
                return false;
            case CompleteModelCallPayload done when visible.ModelCallOf(done.WorkItemName)!.OfferingId != done.OfferingId:
                problem = new CheckProblem("offering-mismatch", "The offering does not match the journaled model call.");
                return false;
            case CompleteModelCallPayload done when visible.ModelCallOf(done.WorkItemName)!.Content is not null:
                problem = new CheckProblem("model-call-completed", "This model call already has a recorded response.");
                return false;
            case RecordModelCallFailurePayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case RecordModelCallFailurePayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case RecordModelCallFailurePayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "RecordModelCallFailure requires the expected revision.");
                return false;
            case RecordModelCallFailurePayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case RecordModelCallFailurePayload failed when visible.ModelCallOf(failed.WorkItemName) is null:
                problem = new CheckProblem("model-call-missing", "This work item has no model call to record a failure for.");
                return false;
            case RecordModelCallFailurePayload failed when visible.ModelCallOf(failed.WorkItemName)!.OfferingId != failed.OfferingId:
                problem = new CheckProblem("offering-mismatch", "The offering does not match the journaled model call.");
                return false;
            case RecordModelCallFailurePayload failed when visible.ModelCallOf(failed.WorkItemName)!.Content is not null:
                problem = new CheckProblem("model-call-completed", "This model call already has a recorded response.");
                return false;
            case RecordModelCallFailurePayload failed when visible.ModelCallOf(failed.WorkItemName)!.FailedAttempts + 1 != failed.Attempt:
                problem = new CheckProblem("attempt-out-of-order", "Failed attempts are recorded one at a time, in order.");
                return false;
            case InvokeCapabilityPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case InvokeCapabilityPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case InvokeCapabilityPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "InvokeCapability requires the expected revision.");
                return false;
            case InvokeCapabilityPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case InvokeCapabilityPayload { Capability: BuiltInTools.RunCommand } or CompleteCapabilityInvocationPayload { Capability: BuiltInTools.RunCommand }:
                // Otherwise an agent could journal a command's result without the command.
                problem = new CheckProblem("command-by-invocation", "A command runs only as an admitted RunCommand, and only the runtime records its result.");
                return false;
            case InvokeCapabilityPayload invoke when visible.CapabilityCallOf(invoke.WorkItemName, invoke.IdempotencyKey) is not null
                || visible.QuestionOf(invoke.WorkItemName, invoke.IdempotencyKey) is not null:
                problem = new CheckProblem("capability-call-exists", "This capability call is already journaled.");
                return false;
            case CompleteCapabilityInvocationPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case CompleteCapabilityInvocationPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case CompleteCapabilityInvocationPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "CompleteCapabilityInvocation requires the expected revision.");
                return false;
            case CompleteCapabilityInvocationPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case CompleteCapabilityInvocationPayload answer when visible.CapabilityCallOf(answer.WorkItemName, answer.IdempotencyKey) is not { } journaled:
                problem = new CheckProblem("capability-call-missing", "No capability call is journaled under this key.");
                return false;
            case CompleteCapabilityInvocationPayload answer when visible.CapabilityCallOf(answer.WorkItemName, answer.IdempotencyKey)!.Capability != answer.Capability:
                problem = new CheckProblem("capability-mismatch", "The capability does not match the journaled call.");
                return false;
            case CompleteCapabilityInvocationPayload answer when visible.CapabilityCallOf(answer.WorkItemName, answer.IdempotencyKey)!.Status is not null:
                problem = new CheckProblem("capability-call-completed", "This capability call already has a recorded answer.");
                return false;
            case CompleteCapabilityInvocationPayload answer when visible.CapabilityCallOf(answer.WorkItemName, answer.IdempotencyKey)!.Sending == false:
                problem = new CheckProblem("capability-call-not-started", "This capability call was not marked as being sent, so it has no answer.");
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
            case PublishArtifactPayload publish when visible.Artifacts.Any(a => a.WorkItemName == publish.WorkItemName && a.Version == publish.Version):
                problem = new CheckProblem("artifact-exists", "This version of the work item's artifact is already published.");
                return false;
            case PublishArtifactPayload publish when publish.Version != visible.Artifacts.Count(a => a.WorkItemName == publish.WorkItemName) + 1:
                problem = new CheckProblem("artifact-version-out-of-order", "Artifact versions are published in order, one after another, with no gaps.");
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
            case BeginStepPayload begin when begin.Inputs?.Any(input => !visible.Artifacts.Any(a => a.WorkItemName == input.WorkItemName
                && a.Version == input.Version && a.ContentHash == input.ContentHash)) == true:
                problem = new CheckProblem("input-mismatch", "A step may pin only artifact versions that are published with the stated hash.");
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
            case CompleteStepPayload done when !visible.HasPublished(done.WorkItemName):
                problem = new CheckProblem("artifact-missing", "A step completes only after its artifact is published.");
                return false;
            case CompleteExecutionPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case CompleteExecutionPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case CompleteExecutionPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "CompleteExecution requires the expected revision.");
                return false;
            case CompleteExecutionPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            case CompleteExecutionPayload when (visible.SplitItems ?? []).Any(item => !visible.Steps.Any(s => s.WorkItemName == item.WorkItemName && s.Outcome is not null)):
                problem = new CheckProblem("split-unfinished", "A split item has not completed, so the execution cannot finish (ADR-0043).");
                return false;
            case CompleteExecutionPayload when visible.Steps.Any(s => s.Outcome is null):
                problem = new CheckProblem("step-open", "An execution completes only after every step completes.");
                return false;
            case CompleteExecutionPayload when visible.ModelCalls.Any(c => c.Content is null && !IsAbandonedFallbackTurn(visible, c)):
                problem = new CheckProblem("model-call-open", "An execution completes only after every model call has a response.");
                return false;
            case CompleteExecutionPayload when visible is { Outcome: { } expected, OutcomeArtifact: null }:
                problem = new CheckProblem("outcome-missing", $"The outcome '{expected.Name}' is the artifact of work item '{expected.WorkItemName}', which has published none.");
                return false;
            case CompleteExecutionPayload when visible is { Outcome: { Contract: { } required } judged, Acceptance: not OutcomeAcceptance.Accepted }:
                problem = new CheckProblem(
                    "outcome-not-accepted",
                    $"The outcome '{judged.Name}' has not passed its contract '{required}' in version {visible.OutcomeArtifact!.Version}: it is {visible.Acceptance} (ADR-0063).");
                return false;
            case FailExecutionPayload when visible is null:
                problem = new CheckProblem("execution-missing", "Execution does not exist.");
                return false;
            case FailExecutionPayload when visible.Phase != ExecutionPhase.Running:
                problem = new CheckProblem("phase-disallows", "Execution is not running.");
                return false;
            case FailExecutionPayload when command.ExpectedRevision is null:
                problem = new CheckProblem("revision-required", "FailExecution requires the expected revision.");
                return false;
            case FailExecutionPayload when command.ExpectedRevision != visible.Revision:
                problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
                return false;
            default:
                problem = default;
                return true;
        }
    }

    /// <summary>State rules for the two commands reactions rest on; they need the catalog as well as the execution.</summary>
    /// <summary>
    /// State rules for an integrity failure (ADR-0041): the execution runs, the named version is stored, and the claim holds. The
    /// stored content must hash to the observed hash, and that must differ from the hash the version carries.
    /// </summary>
    private static bool TryCheckIntegrity(CommandEnvelope command, ExecutionState? visible, RecordArtifactIntegrityFailurePayload integrity, out CheckProblem problem)
    {
        problem = default;
        if (visible is null)
        {
            problem = new CheckProblem("execution-missing", "Execution does not exist.");
            return false;
        }

        if (visible.Phase != ExecutionPhase.Running)
        {
            problem = new CheckProblem("phase-disallows", "Execution is not running.");
            return false;
        }

        if (command.ExpectedRevision is null)
        {
            problem = new CheckProblem("revision-required", "This command requires the expected revision.");
            return false;
        }

        if (command.ExpectedRevision != visible.Revision)
        {
            problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
            return false;
        }

        var stored = visible.Artifacts.FirstOrDefault(artifact => artifact.WorkItemName == integrity.WorkItemName && artifact.Version == integrity.Version);
        if (stored is null)
        {
            problem = new CheckProblem("artifact-missing", "The named version is not published.");
            return false;
        }

        if (stored.ContentHash != integrity.ExpectedHash)
        {
            problem = new CheckProblem("reference-mismatch", "The expected hash is not the hash the version carries.");
            return false;
        }

        var observed = ArtifactHash.Of(stored.Content);
        if (observed != integrity.ObservedHash)
        {
            problem = new CheckProblem("observed-mismatch", "The stored content does not hash to the observed hash.");
            return false;
        }

        if (observed == stored.ContentHash)
        {
            problem = new CheckProblem("integrity-not-failed", "The stored content hashes to the version's hash, so there is no failure to record.");
            return false;
        }

        return true;
    }

    /// <summary>State rules for a verdict (ADR-0031): the execution runs, the draft exists, and no verdict for it under this criterion yet.</summary>
    /// <summary>State rules for a gate verdict (ADR-0044): the execution runs, the draft exists, and it has no verdict yet.</summary>
    private static bool TryCheckGateVerdict(CommandEnvelope command, ExecutionState? visible, RecordGateVerdictPayload verdict, out CheckProblem problem)
    {
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (!visible!.ModelCalls.Any(call => call.WorkItemName == verdict.WorkItemName && call.Turn == verdict.Draft && call.Content is not null))
        {
            problem = new CheckProblem("draft-missing", "A verdict names a draft that has been recorded.");
            return false;
        }

        if (visible.GateVerdictOf(verdict.WorkItemName, verdict.Draft) is not null)
        {
            problem = new CheckProblem("verdict-exists", "This draft already has a gate verdict.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// A verdict on an outcome follows from its criteria's results (ADR-0063, point 7): it is Failed when a mandatory criterion failed,
    /// Inconclusive when none failed and one could not be decided, and Passed otherwise. So no verdict contradicts its own evidence.
    /// </summary>
    private static bool TryCheckOutcomeResults(RecordOutcomeVerdictPayload verdict, out CheckProblem problem)
    {
        if (verdict.Results is null || verdict.Results.Any(result => result is null || !QualityOutcomes.IsKnown(result.Outcome)))
        {
            problem = new CheckProblem("results", "A verdict on an outcome carries each criterion's result, which is Passed, Failed or Inconclusive.");
            return false;
        }

        foreach (var result in verdict.Results)
        {
            if (!CheckText(result.Criterion, "criterion", "Criterion", MaxNameLength, out problem)
                || (result.Rationale is not null && !CheckText(result.Rationale, "rationale", "Rationale", MaxReasonLength, out problem)))
            {
                return false;
            }

            if (result.Score is < 0m or > 1m || result.Confidence is < 0m or > 1m)
            {
                problem = new CheckProblem("score", "A score and a confidence lie between 0 and 1.");
                return false;
            }
        }

        if (verdict.Results.Select(result => result.Criterion).Distinct(StringComparer.Ordinal).Count() != verdict.Results.Count)
        {
            problem = new CheckProblem("criterion", "A verdict on an outcome has one result for each criterion.");
            return false;
        }

        var notPassed = verdict.Results.Where(result => result.Mandatory && result.Outcome != QualityOutcomes.Passed).ToArray();
        var follows = notPassed.Length == 0 ? QualityOutcomes.Passed
            : notPassed.Any(result => result.Outcome == QualityOutcomes.Failed) ? QualityOutcomes.Failed
            : QualityOutcomes.Inconclusive;
        if (verdict.Outcome != follows || verdict.NotPassed is null
            || !verdict.NotPassed.ToHashSet(StringComparer.Ordinal).SetEquals(notPassed.Select(result => result.Criterion)))
        {
            problem = new CheckProblem("verdict-contradicts-results",
                "A verdict on an outcome follows from its results, and lists exactly the mandatory criteria that did not pass.");
            return false;
        }

        problem = default;
        return true;
    }

    /// <summary>
    /// State rules for a verdict on the outcome (ADR-0063, points 5 and 6). It is about the contract recorded when the execution
    /// started and a published version of the outcome's artifact. Only the runtime records it, so no grant lets an agent or a person
    /// accept an outcome. A Passed or Failed verdict is final for its version, so an outcome is not judged again until it passes.
    /// </summary>
    private static bool TryCheckOutcomeVerdict(CommandEnvelope command, ExecutionState? visible, RecordOutcomeVerdictPayload verdict, out CheckProblem problem)
    {
        if (command.Issuer!.Origin != CommandOrigin.System)
        {
            problem = new CheckProblem("outcome-verdict-not-runtime", "Only the runtime's quality engine records a verdict on an outcome.");
            return false;
        }

        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.Outcome is not { Contract: { } contract } outcome)
        {
            problem = new CheckProblem("outcome-contract-missing", "This execution started without an outcome contract.");
            return false;
        }

        if (verdict.Contract != contract || verdict.Artifact.WorkItemName != outcome.WorkItemName)
        {
            problem = new CheckProblem("outcome-mismatch", $"The outcome is the artifact of work item '{outcome.WorkItemName}', judged by contract '{contract}'.");
            return false;
        }

        var stored = visible.Artifacts.FirstOrDefault(artifact => artifact.WorkItemName == outcome.WorkItemName && artifact.Version == verdict.Artifact.Version);
        if (stored is null)
        {
            problem = new CheckProblem("artifact-missing", "The named version is not published.");
            return false;
        }

        if (stored.ContentHash != verdict.Artifact.ContentHash)
        {
            problem = new CheckProblem("reference-mismatch", "The hash is not the hash the version carries.");
            return false;
        }

        if ((visible.OutcomeVerdicts ?? []).Any(earlier => earlier.Artifact.Version == stored.Version && earlier.Outcome != QualityOutcomes.Inconclusive))
        {
            problem = new CheckProblem("verdict-exists", "This version of the outcome already has a verdict.");
            return false;
        }

        return true;
    }

    /// <summary>An outcome allows repairs only with a contract, because a repair answers that contract's verdict.</summary>
    private static bool TryCheckMaxRepairs(OutcomeDeclaration outcome, out CheckProblem problem)
    {
        problem = default;
        if (outcome.MaxRepairs < 0 || (outcome.MaxRepairs > 0 && outcome.Contract is null))
        {
            problem = new CheckProblem("outcome-repairs", "The number of repairs is 0 or more, and it is 0 for an outcome without a contract.");
            return false;
        }

        return true;
    }

    /// <summary>The shape of a repair, before any state is read (ADR-0063, point 10).</summary>
    private static bool TryCheckRepairShape(ProposeRepairPayload repair, out CheckProblem problem)
    {
        if (repair.Answers is null || repair.Answers.Version < 1 || string.IsNullOrWhiteSpace(repair.Answers.ContentHash))
        {
            problem = new CheckProblem("artifact-reference", "A repair names the rejected artifact version, counted from 1, and its hash.");
            return false;
        }

        if (repair.Kind != RepairKinds.Revise)
        {
            problem = new CheckProblem("repair-kind", $"The only kind of repair is '{RepairKinds.Revise}'.");
            return false;
        }

        if (repair.Need is not { ModelCalls: >= 1, Usd: null or >= 0m, Tokens: null or >= 0 })
        {
            problem = new CheckProblem("repair-need", "A repair needs at least one model call, and neither a negative cost nor a negative number of tokens.");
            return false;
        }

        if (repair.Criteria is not { Count: > 0 } criteria || criteria.Distinct(StringComparer.Ordinal).Count() != criteria.Count)
        {
            problem = new CheckProblem("criterion", "A repair names each criterion it addresses once, and at least one.");
            return false;
        }

        foreach (var criterion in criteria)
        {
            if (!CheckText(criterion, "criterion", "Criterion", MaxNameLength, out problem))
            {
                return false;
            }
        }

        return CheckText(repair.Answers.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
            && CheckText(repair.Target, "work-item-name", "The work item to repair", MaxNameLength, out problem);
    }

    /// <summary>
    /// State rules for a repair (ADR-0063, points 10 to 15). Only the runtime asks for one. It answers the Failed verdict on the outcome's
    /// current version, for every criterion that failed on it and for no other, and it revises the work item that produced that version.
    /// A round must be left, and all other work must be finished, so one repair runs at a time.
    /// </summary>
    private static bool TryCheckRepair(CommandEnvelope command, ExecutionState? visible, ProposeRepairPayload repair, out CheckProblem problem)
    {
        if (command.Issuer!.Origin != CommandOrigin.System)
        {
            problem = new CheckProblem("repair-not-runtime", "Only the runtime asks for a repair.");
            return false;
        }

        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.Outcome is not { Contract: { } contract } outcome)
        {
            problem = new CheckProblem("outcome-contract-missing", "This execution started without an outcome contract.");
            return false;
        }

        if (repair.Target != outcome.WorkItemName || repair.Answers.WorkItemName != outcome.WorkItemName)
        {
            problem = new CheckProblem("repair-target", $"A repair revises the work item that produced the outcome, '{outcome.WorkItemName}'.");
            return false;
        }

        if (visible.CurrentOutcomeVerdict is not { } verdict || verdict.Artifact != repair.Answers)
        {
            problem = new CheckProblem("verdict-not-current", "A repair answers the latest verdict on the current version of the outcome.");
            return false;
        }

        if (verdict.Outcome != QualityOutcomes.Failed)
        {
            problem = new CheckProblem("verdict-not-failed", $"Only a Failed verdict is repaired, and this one is {verdict.Outcome}.");
            return false;
        }

        var failed = verdict.Results.Where(result => result.Outcome == QualityOutcomes.Failed).Select(result => result.Criterion);
        if (!repair.Criteria.ToHashSet(StringComparer.Ordinal).SetEquals(failed))
        {
            problem = new CheckProblem("repair-criteria", "A repair addresses every criterion that failed, and no other.");
            return false;
        }

        var made = visible.Repairs?.Count ?? 0;
        if (made >= outcome.MaxRepairs)
        {
            problem = new CheckProblem("repair-limit", $"Contract '{contract}' allows {outcome.MaxRepairs} repair(s) of the outcome, and {made} were made.");
            return false;
        }

        if (visible.OpenRepair is not null || visible.Steps.Any(step => step.Outcome is null))
        {
            problem = new CheckProblem("work-unfinished", "A repair starts only after all other work, with an earlier repair, has finished.");
            return false;
        }

        if (visible.Steps.FirstOrDefault(step => step.WorkItemName == repair.Target) is not { Agent: not null })
        {
            problem = new CheckProblem("repair-agent-unknown", $"No step records which agent finished '{repair.Target}', so nobody can revise it.");
            return false;
        }

        var name = RepairWorkItem.NameOf(repair.Target, made + 1);
        if (name.Length > MaxNameLength)
        {
            problem = new CheckProblem("field-too-long", $"The repair's name exceeds {MaxNameLength} characters.");
            return false;
        }

        if (NameInUse(visible, name))
        {
            problem = new CheckProblem("repair-name-taken", $"The execution already has a work item named '{name}'.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// What an admitted repair may do, and what nothing else may (ADR-0063, points 10 and 11). Its step runs under the agent it was
    /// admitted for. It publishes one next version of its target's artifact and none of its own. Once an outcome has a verdict that is not
    /// Passed, only repairs give it more versions, so none gets round the limit.
    /// </summary>
    private static bool TryCheckRepairWork(CommandEnvelope command, ExecutionState visible, out CheckProblem problem)
    {
        problem = default;
        switch (command.Payload)
        {
            case BeginStepPayload begin when visible.RepairNamed(begin.WorkItemName) is { } repair && begin.Agent != repair.Agent:
                problem = new CheckProblem("repair-agent", $"The repair of '{repair.Target}' runs under its agent, '{repair.Agent}'.");
                return false;
            case PublishArtifactPayload publish when visible.RepairNamed(publish.WorkItemName) is { } repair:
                problem = new CheckProblem("repair-artifact", $"A repair publishes the next version of '{repair.Target}', and no artifact of its own.");
                return false;
            case PublishArtifactPayload publish when publish.WorkItemName == visible.Outcome?.WorkItemName
                && (visible.Repairs is { Count: > 0 } || visible.CurrentOutcomeVerdict is { Outcome: not QualityOutcomes.Passed })
                && !(visible.OpenRepair is { } open && !visible.HasPublished(open.WorkItemName)
                    && visible.Steps.Any(step => step.WorkItemName == open.WorkItemName && step.Agent == command.Issuer!.Id.Value)):
                problem = new CheckProblem("repair-required", "An outcome that was not accepted gets another version only from an open repair, once, by the agent of that repair.");
                return false;
            default:
                return true;
        }
    }

    /// <summary>Why the budget has no room left for what a repair needs at least, or null when it has.</summary>
    private CheckProblem? RepairBudgetProblem(RepairNeed need, ExecutionState state)
    {
        var calls = _catalog.ReserveModelCall(state.ModelCalls.Count, need.ModelCalls);
        var money = _catalog.ReserveMoney(state.MoneyCommitted(), need.Usd);
        var tokens = _catalog.ReserveTokens(state.TokensCommitted(), need.Tokens);
        return calls == ModelCallBudgetDecision.Exhausted ? new CheckProblem("budget-exhausted", "The repair needs more model calls than the budget has left.")
            : money == ModelCallBudgetDecision.Exhausted ? new CheckProblem("money-exhausted", "The repair needs more money than the budget has left.")
            : tokens == ModelCallBudgetDecision.Exhausted ? new CheckProblem("tokens-exhausted", "The repair needs more tokens than the budget has left.")
            : new[] { calls, money, tokens }.Contains(ModelCallBudgetDecision.Unevaluable)
                ? new CheckProblem("budget-unevaluable", "The repair cannot be checked against the budget: it does not say what it needs of a limited resource, or a limit cannot be read.")
                : null;
    }

    /// <summary>The repair as the kernel records it. The kernel names it, counts its round, and takes its agent from the target's finished step.</summary>
    private static RepairWorkItem RepairItemFor(ProposeRepairPayload repair, ExecutionState visible)
    {
        var round = (visible.Repairs?.Count ?? 0) + 1;
        var agent = visible.Steps.First(step => step.WorkItemName == repair.Target).Agent!;
        return new RepairWorkItem(RepairWorkItem.NameOf(repair.Target, round), repair.Target, repair.Kind, round, agent, repair.Answers, repair.Criteria);
    }

    /// <summary>
    /// The repair's event: the added work item, the verdict it answers, and the other work items that read the version it replaces. Those
    /// keep what they made and do not run again (ADR-0063, point 12).
    /// </summary>
    private static string RepairEvent(ProposeRepairPayload proposed, RepairWorkItem repair, ExecutionState visible)
    {
        bool Read(IReadOnlyList<ArtifactReference>? inputs) => inputs?.Contains(repair.Answers) == true;
        return JsonSerializer.Serialize(new
        {
            workItemName = repair.WorkItemName,
            origin = RepairWorkItem.Origin,
            kind = repair.Kind,
            target = repair.Target,
            agent = repair.Agent,
            round = repair.Round,
            maxRounds = visible.Outcome!.MaxRepairs,
            contract = visible.Outcome.Contract,
            answers = new { version = repair.Answers.Version, contentHash = repair.Answers.ContentHash },
            criteria = repair.Criteria,
            need = new { modelCalls = proposed.Need.ModelCalls, usd = proposed.Need.Usd, tokens = proposed.Need.Tokens },
            readBy = visible.Steps
                .Where(step => Read(step.Inputs) || visible.ModelCalls.Any(call => call.WorkItemName == step.WorkItemName && Read(call.Inputs)))
                .Select(step => step.WorkItemName),
        });
    }

    private static bool TryCheckVerdict(CommandEnvelope command, ExecutionState? visible, RecordQualityVerdictPayload verdict, out CheckProblem problem)
    {
        problem = default;
        if (visible is null)
        {
            problem = new CheckProblem("execution-missing", "Execution does not exist.");
            return false;
        }

        if (visible.Phase != ExecutionPhase.Running)
        {
            problem = new CheckProblem("phase-disallows", "Execution is not running.");
            return false;
        }

        if (command.ExpectedRevision is null)
        {
            problem = new CheckProblem("revision-required", "This command requires the expected revision.");
            return false;
        }

        if (command.ExpectedRevision != visible.Revision)
        {
            problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
            return false;
        }

        if (!visible.ModelCalls.Any(call => call.WorkItemName == verdict.WorkItemName && call.Turn == verdict.Draft && call.Content is not null))
        {
            problem = new CheckProblem("draft-missing", "A verdict names a draft that has been recorded.");
            return false;
        }

        if (visible.VerdictOf(verdict.WorkItemName, verdict.Draft, verdict.Criterion) is not null)
        {
            problem = new CheckProblem("verdict-exists", "This draft already has a verdict under this criterion.");
            return false;
        }

        return true;
    }

    private const string TimerNotDue = "timer-not-due";

    /// <summary>State rules for timers (ADR-0050): the execution runs, a name is used once, and only a timer still set is cancelled or, once due, fired.</summary>
    private bool TryCheckTimer(CommandEnvelope command, ExecutionState? visible, out CheckProblem problem)
    {
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (command.Payload is SetTimerPayload set)
        {
            if (set.TimerName.StartsWith(Question.DeadlinePrefix, StringComparison.Ordinal)
                || set.TimerName.StartsWith(ApprovalRequest.DeadlinePrefix, StringComparison.Ordinal))
            {
                problem = new CheckProblem("timer-reserved", "Only a human request sets its own deadline.");
                return false;
            }

            if (visible!.TimerNamed(set.TimerName) is not null)
            {
                problem = new CheckProblem("timer-exists", "This execution already has a timer with this name.");
                return false;
            }

            return true;
        }

        var name = command.Payload is CancelTimerPayload cancel ? cancel.TimerName : ((FireTimerPayload)command.Payload).TimerName;
        if (visible!.TimerNamed(name) is not { Status: TimerStatus.Set } timer)
        {
            problem = new CheckProblem("timer-not-set", "This execution has no such timer still set.");
            return false;
        }

        if (timer.Purpose is TimerPurposes.QuestionExpiry or TimerPurposes.ApprovalExpiry && command.Payload is CancelTimerPayload)
        {
            problem = new CheckProblem("timer-reserved", "Only resolving the human request cancels its deadline.");
            return false;
        }

        if (command.Payload is FireTimerPayload && _clock.GetUtcNow() < timer.DueAt)
        {
            problem = new CheckProblem(TimerNotDue, "The timer is not due yet.");
            return false;
        }

        return true;
    }

    private const int MaxInteractionChars = 4_000;

    /// <summary>State rules for spaces and interactions (ADR-0042): the execution runs, the space exists, and both agents are members.</summary>
    private static bool TryCheckSpace(CommandEnvelope command, ExecutionState? visible, out CheckProblem problem)
    {
        problem = default;
        if (visible is null)
        {
            problem = new CheckProblem("execution-missing", "Execution does not exist.");
            return false;
        }

        if (visible.Phase != ExecutionPhase.Running)
        {
            problem = new CheckProblem("phase-disallows", "Execution is not running.");
            return false;
        }

        if (command.ExpectedRevision is null)
        {
            problem = new CheckProblem("revision-required", "This command requires the expected revision.");
            return false;
        }

        if (command.ExpectedRevision != visible.Revision)
        {
            problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
            return false;
        }

        switch (command.Payload)
        {
            case DefineSpacePayload define when visible.SpaceNamed(define.SpaceName) is not null:
                problem = new CheckProblem("space-exists", "This execution already defines a space with this name.");
                return false;
            case PostInteractionPayload posted:
                if (command.Issuer.Id.Value != posted.Sender)
                {
                    problem = new CheckProblem("sender-mismatch", "An agent may post only as itself.");
                    return false;
                }

                if (visible.SpaceNamed(posted.SpaceName) is not { } space)
                {
                    problem = new CheckProblem("space-missing", "This execution defines no space with that name.");
                    return false;
                }

                if (!space.Members.Contains(posted.Sender) || !space.Members.Contains(posted.Recipient))
                {
                    problem = new CheckProblem("not-a-member", "Sender and recipient must both be members of the space.");
                    return false;
                }

                if (posted.Artifact is { } referred && !visible.Artifacts.Any(a => a.WorkItemName == referred.WorkItemName
                    && a.Version == referred.Version && a.ContentHash == referred.ContentHash))
                {
                    problem = new CheckProblem("artifact-mismatch", "A referred artifact must be a published version with the stated hash.");
                    return false;
                }

                return true;
        }

        return true;
    }

    private bool TryCheckReaction(CommandEnvelope command, ExecutionState? visible, out CheckProblem problem)
    {
        problem = default;
        if (command.Payload is DelegatePayload delegation)
        {
            return TryCheckDelegation(command, visible, delegation, out problem);
        }

        if (command.Payload is AcceptDelegationPayload acceptance)
        {
            return TryCheckAcceptance(command, visible, acceptance, out problem);
        }

        if (command.Payload is DelegateExternalPayload external)
        {
            return TryCheckExternalDelegation(command, visible, external, out problem);
        }

        if (command.Payload is RecordExternalDelegationPayload recordedExternal)
        {
            return TryCheckExternalProgress(command, visible, recordedExternal, out problem);
        }

        if (command.Payload is ProposeSplitPayload proposedSplit)
        {
            return TryCheckSplit(command, visible, proposedSplit, out problem);
        }

        if (command.Payload is ProposeRepairPayload proposedRepair)
        {
            return TryCheckRepair(command, visible, proposedRepair, out problem);
        }

        if (command.Payload is BeginStepPayload or PublishArtifactPayload)
        {
            return TryCheckRepairWork(command, visible!, out problem);
        }

        if (command.Payload is SetTimerPayload or CancelTimerPayload or FireTimerPayload)
        {
            return TryCheckTimer(command, visible, out problem);
        }

        if (command.Payload is RecordToolAnswerPayload toolAnswer)
        {
            return TryCheckToolAnswer(command, visible, toolAnswer, out problem);
        }

        if (command.Payload is AskQuestionPayload asked)
        {
            return TryCheckAsk(command, visible, asked, out problem);
        }

        if (command.Payload is AnswerQuestionPayload answered)
        {
            return TryCheckAnswer(command, visible, answered, out problem);
        }

        if (command.Payload is DecideApprovalPayload decided)
        {
            return TryCheckDecideApproval(command, visible, decided, out problem);
        }

        if (command.Payload is RunCommandPayload runCmd)
        {
            return TryCheckRunCommand(command, visible, runCmd, out problem);
        }

        if (command.Payload is BeginCapabilityInvocationPayload sending)
        {
            return TryCheckBeginInvocation(command, visible, sending, out problem);
        }

        if (command.Payload is BeginCommandRunPayload starting)
        {
            return TryCheckCommandRecord(command, visible, starting.WorkItemName, starting.CallKey, started: false, out problem);
        }

        if (command.Payload is CompleteCommandRunPayload ended)
        {
            return TryCheckCommandRecord(command, visible, ended.WorkItemName, ended.CallKey, started: true, out problem);
        }

        if (command.Payload is RecordArtifactIntegrityFailurePayload integrity)
        {
            return TryCheckIntegrity(command, visible, integrity, out problem);
        }

        if (command.Payload is RecordQualityVerdictPayload verdict)
        {
            return TryCheckVerdict(command, visible, verdict, out problem);
        }

        if (command.Payload is RecordGateVerdictPayload gateVerdict)
        {
            return TryCheckGateVerdict(command, visible, gateVerdict, out problem);
        }

        if (command.Payload is RecordOutcomeVerdictPayload outcomeVerdict)
        {
            return TryCheckOutcomeVerdict(command, visible, outcomeVerdict, out problem);
        }

        if (command.Payload is DefineSpacePayload or PostInteractionPayload)
        {
            return TryCheckSpace(command, visible, out problem);
        }

        if (command.Payload is BeginModelCallPayload call
            && visible?.AllocationOf(call.WorkItemName) is { } allocation && allocation.OfferingId != call.OfferingId)
        {
            problem = new CheckProblem("allocation-mismatch", "The offering is not the one allocated to this work item.");
            return false;
        }

        if (command.Payload is not (RecordBudgetThresholdPayload or SwitchAgentProfilePayload or AllocatePayload))
        {
            return true;
        }

        if (visible is null)
        {
            problem = new CheckProblem("execution-missing", "Execution does not exist.");
        }
        else if (visible.Phase != ExecutionPhase.Running)
        {
            problem = new CheckProblem("phase-disallows", "Execution is not running.");
        }
        else if (command.ExpectedRevision != visible.Revision)
        {
            problem = new CheckProblem("revision-mismatch", "Expected revision does not match the execution.");
        }
        else if (command.Payload is RecordBudgetThresholdPayload)
        {
            if (visible.BudgetThresholdReached)
            {
                problem = new CheckProblem("threshold-recorded", "The budget threshold is already recorded.");
            }
            else if (!_catalog.ThresholdCrossed(visible))
            {
                problem = new CheckProblem("threshold-not-reached", "Spend has not reached the budget threshold.");
            }
        }
        else if (command.Payload is SwitchAgentProfilePayload switched)
        {
            if (!_catalog.Declares(switched.AgentName, switched.Profile))
            {
                problem = new CheckProblem("profile-unknown", "The agent declares no profile with that name.");
            }
            else if (visible.ProfileOf(switched.AgentName) == switched.Profile)
            {
                problem = new CheckProblem("profile-unchanged", "The agent already uses that profile.");
            }
        }

        else if (command.Payload is AllocatePayload allocate && visible.ModelCalls.Any(c => c.WorkItemName == allocate.WorkItemName))
        {
            problem = new CheckProblem("model-call-exists", "A journaled call keeps its offering; it cannot be reallocated.");
        }

        return problem.Rule is null;
    }

    private async Task<AdmissionResult> RejectAsync(
        long epoch,
        CommandEnvelope command,
        AdmissionStage stage,
        string rule,
        string code,
        string message,
        List<StageTrace> trace,
        bool appendToExecution,
        CancellationToken cancellationToken,
        long? expectedRevision = null)
    {
        trace.Add(new StageTrace(stage, rule, StageOutcome.Rejected));
        if (!CanRecord(command))
        {
            return new AdmissionResult(false, false, stage, rule, code, message, null, trace);
        }

        var record = Remember(command, accepted: false, stage, rule, code, message);
        var outcome = await _store.CommitAsync(epoch, new RecordRejectionCommit(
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
            appendToExecution, expectedRevision), cancellationToken).ConfigureAwait(false);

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
            CommitOutcomeKind.Duplicate => await FromRecordAsync(outcome.Record!, command.ExecutionId, cancellationToken).ConfigureAwait(false),
            CommitOutcomeKind.StaleEpoch => Stale(trace),
            CommitOutcomeKind.Conflict => await ConflictAtApplyAsync(command, trace, cancellationToken).ConfigureAwait(false),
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

    private async Task<AdmissionResult> ConflictAtApplyAsync(CommandEnvelope command, List<StageTrace> trace, CancellationToken cancellationToken)
    {
        // Permission already passed, so the caller may see the state it lost the race to.
        var row = await _store.FindExecutionAsync(command.ExecutionId, cancellationToken).ConfigureAwait(false);
        return Conflict(
            trace,
            AdmissionStage.Apply,
            "concurrent-modification",
            "Execution state changed before the command could commit. Retry it.",
            row is not null && row.Tenant == command.Tenant ? row : null);
    }

    /// <summary>Nothing was written and the key was not used; <paramref name="current"/> lets the caller retry.</summary>
    private static AdmissionResult Conflict(List<StageTrace> trace, AdmissionStage stage, string rule, string message, ExecutionState? current)
    {
        trace.Add(new StageTrace(stage, rule, StageOutcome.Rejected));
        return new AdmissionResult(false, false, stage, rule, "conflict", message, current, trace);
    }

    private static IdempotencyRecord Remember(
        CommandEnvelope command,
        bool accepted,
        AdmissionStage stage,
        string rule,
        string? rejectionCode,
        string message) =>
        new(command.Tenant, command.IdempotencyKey, accepted, stage, rule, rejectionCode, message, command.ExecutionId);

    private AskQuestionCommit AskCommitFor(CommandEnvelope command, IdempotencyRecord record, ExecutionState visible, AskQuestionPayload asked)
    {
        var question = new Question(
            "question-" + ((visible.Questions?.Count ?? 0) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            asked.WorkItemName,
            asked.CallKey,
            command.Issuer!.Id.Value,
            asked.Question,
            asked.Choices ?? [],
            _catalog.AskRoleFor(command.Issuer.Id) ?? throw new InvalidOperationException("Autonomy admits a question only with a role."));
        var now = _clock.GetUtcNow();
        var timeout = _catalog.AskTimeoutFor(command.Issuer.Id, question.Role);
        var dueAt = Stored(now + (timeout > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue - now : timeout));
        var deadline = new DurableTimer(question.DeadlineTimerName, TimerPurposes.QuestionExpiry, dueAt);
        return new AskQuestionCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.QuestionAsked, JsonSerializer.Serialize(new
            {
                questionId = question.Id,
                workItem = question.WorkItemName,
                callKey = question.CallKey,
                asker = question.Asker,
                role = question.Role,
                dueAt,
            })),
            command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
            question,
            deadline);
    }

    private RecordExternalDelegationCommit RecordExternalCommitFor(
        CommandEnvelope command, IdempotencyRecord record, ExecutionState visible, RecordExternalDelegationPayload recorded)
    {
        var index = visible.OpenExternalDelegationIndex(recorded.WorkItemName);
        var open = visible.ExternalDelegations![index];
        var status = Enum.Parse<ExternalDelegationStatus>(recorded.Status);
        var next = open with
        {
            Status = status,
            TaskId = recorded.TaskId ?? open.TaskId,
            TaskState = recorded.TaskState ?? open.TaskState,
            Reason = recorded.Reason,
        };

        // A2A reports no cost, so an ended delegation settles at the price reserved for it (ADR-0055, Consequences).
        var ended = status is ExternalDelegationStatus.Completed or ExternalDelegationStatus.Failed;
        return new RecordExternalDelegationCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.ExternalDelegationUpdated, JsonSerializer.Serialize(new
            {
                workItem = next.WorkItemName,
                agent = next.Agent,
                status = next.Status.ToString(),
                taskId = next.TaskId,
                taskState = next.TaskState,
                reason = next.Reason,
                settledUsd = ended ? next.ReservedUsd : (decimal?)null,
            })),
            command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
            index,
            next);
    }

    private DelegateExternalCommit DelegateExternalCommitFor(CommandEnvelope command, IdempotencyRecord record, DelegateExternalPayload external)
    {
        var declared = _catalog.ExternalAgent(external.Agent)!;
        return new DelegateExternalCommit(
            command.Tenant,
            command.ExecutionId,
            record,
            EventFor(command, EventTypes.ExternalDelegationRequested, JsonSerializer.Serialize(new
            {
                workItem = external.WorkItemName,
                agent = declared.Name,
                skill = declared.Skill,
                cardHash = declared.CardHash,
                reservedUsd = declared.PricePerTaskUsd,
            })),
            command.ExpectedRevision ?? throw new InvalidOperationException("State stage requires a revision."),
            new ExternalDelegation(
                external.WorkItemName, command.Issuer!.Id.Value, declared.Name, declared.Skill, declared.CardHash, declared.PricePerTaskUsd,
                ExternalDelegationStatus.Requested));
    }

    /// <summary>
    /// The started event: the application, its input and, when there are any, the checked package the host runs (ADR-0045) and the
    /// outcome the execution must produce (ADR-0063).
    /// </summary>
    private static string StartedEvent(StartExecutionPayload start)
    {
        var started = new Dictionary<string, object?> { ["applicationName"] = start.ApplicationName, ["input"] = start.Input };
        if (start.Package is { } package)
        {
            started["package"] = new { identity = package.Identity, version = package.Version };
        }

        if (start.Outcome is { } outcome)
        {
            started["outcome"] = outcome.MaxRepairs == 0
                ? new { name = outcome.Name, workItemName = outcome.WorkItemName, contract = outcome.Contract }
                : new { name = outcome.Name, workItemName = outcome.WorkItemName, contract = outcome.Contract, maxRepairs = outcome.MaxRepairs };
        }

        return JsonSerializer.Serialize(started);
    }

    /// <summary>
    /// The event that ends an execution: why, when it did not complete, and how its outcome stands (ADR-0063, point 4). The artifact is
    /// the version that is the outcome, or null when nothing was published for it.
    /// </summary>
    private static string EndedEvent(ExecutionState state, string? reason)
    {
        var ended = new Dictionary<string, object?>();
        if (reason is not null)
        {
            ended["reason"] = reason;
        }

        ended["acceptance"] = state.Acceptance.ToString();
        if (state.Outcome is { } outcome)
        {
            ended["outcome"] = new
            {
                name = outcome.Name,
                workItemName = outcome.WorkItemName,
                contract = outcome.Contract,
                artifact = state.OutcomeArtifact is { } artifact ? new { version = artifact.Version, contentHash = artifact.ContentHash } : null,
                notPassed = state.CurrentOutcomeVerdict?.NotPassed ?? [],
            };
        }

        return JsonSerializer.Serialize(ended);
    }

    /// <summary>
    /// The step's start. It says when the step reads the application's input beside its pinned versions (ADR-0041), and when its answer
    /// is checked against its declared type (ADR-0065), so a resumed run knows. A step that began before steps recorded these read its
    /// versions alone and is not checked.
    /// </summary>
    private static string StepStartedEvent(BeginStepPayload step)
    {
        var started = new Dictionary<string, object> { ["workItemName"] = step.WorkItemName, ["stepNumber"] = step.StepNumber };
        if (step.WithApplicationInput)
        {
            started["withApplicationInput"] = true;
        }

        if (step.ChecksResult)
        {
            started["checksResult"] = true;
        }

        return JsonSerializer.Serialize(started);
    }

    /// <summary>A published artifact. The format is named only when there is one, so the event of a text artifact is as it always was.</summary>
    private static string ArtifactPublishedEvent(PublishArtifactPayload publish)
    {
        var published = new Dictionary<string, object>
        {
            ["workItemName"] = publish.WorkItemName,
            ["artifactType"] = publish.ArtifactType,
            ["offeringId"] = publish.OfferingId,
            ["content"] = publish.Content,
            ["version"] = publish.Version,
        };
        if (publish.Format is { } format)
        {
            published["format"] = format;
        }

        return JsonSerializer.Serialize(published);
    }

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

    // One key per command for permission, autonomy and policy alike (ADR-0037), so a grant and a
    // rule about the same action can never disagree about which action they mean.
    /// <summary>An agent runs a declared command only from the open step of a work item it is working on (ADR-0058, decision 5).</summary>
    private static bool TryCheckRunCommand(CommandEnvelope command, ExecutionState? visible, RunCommandPayload runCmd, out CheckProblem problem)
    {
        problem = default;
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        var step = visible!.Steps.FirstOrDefault(journal => journal.WorkItemName == runCmd.WorkItemName && journal.Outcome is null);
        if (step is null)
        {
            problem = new CheckProblem("step-not-open", "A command is run from an open step.");
            return false;
        }

        if (step.Agent is null || step.Agent != command.Issuer!.Id.Value)
        {
            problem = new CheckProblem("run-not-assignee", "Only the agent working on a work item may run a command from it.");
            return false;
        }

        if (runCmd.CallKey is not null
            && (visible.CapabilityCallOf(runCmd.WorkItemName, runCmd.CallKey) is not null || visible.QuestionOf(runCmd.WorkItemName, runCmd.CallKey) is not null))
        {
            problem = new CheckProblem("command-exists", "This tool call is already journaled.");
            return false;
        }

        return true;
    }

    /// <summary>The runtime marks an admitted call as being sent, once (ADR-0064, point 3). A call from before the mark was kept never gets one.</summary>
    private static bool TryCheckBeginInvocation(CommandEnvelope command, ExecutionState? visible, BeginCapabilityInvocationPayload sending, out CheckProblem problem)
    {
        if (command.Issuer!.Origin != CommandOrigin.System)
        {
            problem = new CheckProblem("capability-record-not-runtime", "Only the runtime records that a tool call is being sent.");
            return false;
        }

        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.CapabilityCallOf(sending.WorkItemName, sending.IdempotencyKey) is not { } call)
        {
            problem = new CheckProblem("capability-call-missing", "No capability call is journaled under this key.");
            return false;
        }

        if (call is not { Status: null, Sending: false })
        {
            problem = new CheckProblem("capability-call-started", "This capability call was already sent, or never had a mark; it is not marked again.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// State rules for the runtime's own record of a command (ADR-0058, decision 5): it was admitted, it starts once, and its result is
    /// recorded once, after it started. Only the runtime writes this record, so an agent can never claim a result.
    /// </summary>
    private static bool TryCheckCommandRecord(CommandEnvelope command, ExecutionState? visible, string workItem, string callKey, bool started, out CheckProblem problem)
    {
        if (command.Issuer!.Origin != CommandOrigin.System)
        {
            problem = new CheckProblem("command-record-not-runtime", "Only the runtime records that a command started or how it ended.");
            return false;
        }

        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.CapabilityCallOf(workItem, callKey) is not { Capability: BuiltInTools.RunCommand, EffectClass: AdmissionActions.CommandRun, Status: null })
        {
            problem = new CheckProblem("command-not-open", "No admitted command without a result is journaled under this key.");
            return false;
        }

        if (visible.CapabilityCallOf(workItem, BuiltInTools.StartedKey(callKey)) is not null != started)
        {
            problem = started
                ? new CheckProblem("command-not-started", "This command has not started.")
                : new CheckProblem("command-started", "This command already started; it is never started twice.");
            return false;
        }

        return true;
    }

    private static int CommandRunStatus(string outcome) => outcome switch
    {
        CommandRunOutcomes.Exited => 200,
        CommandRunOutcomes.Stopped => 408,
        CommandRunOutcomes.OutOfMemory => 507,
        CommandRunOutcomes.Interrupted => 409,
        _ => 503,
    };

    /// <summary>What the model reads: how the command ended, then its cut output.</summary>
    private static string CommandRunAnswer(CompleteCommandRunPayload ended)
    {
        var ran = (ended.DurationMs / 1000m).ToString("0.0", CultureInfo.InvariantCulture) + " s";
        var ending = ended.Outcome switch
        {
            // 128 + SIGKILL. The container tool does not always say that the memory limit was the reason, so the answer says what is known.
            CommandRunOutcomes.Exited when ended.ExitCode == 137 => $"exit code 137 after {ran}: it was killed, most often for passing its memory limit, and may not have finished",
            CommandRunOutcomes.Exited => $"exit code {ended.ExitCode!.Value.ToString(CultureInfo.InvariantCulture)} after {ran}",
            CommandRunOutcomes.Stopped => $"stopped at its time limit, after {ran}; it did not finish",
            CommandRunOutcomes.OutOfMemory => $"killed at its memory limit, after {ran}; it did not finish",
            CommandRunOutcomes.Interrupted => "interrupted: the runtime stopped while the command was running, so how it ended is not known. It was not run again. Its changes to the workspace may be incomplete",
            _ => "the sandbox could not run the command",
        };
        return ended.Output.Length == 0 ? ending + "\n[no output]" : ending + "\n" + ended.Output;
    }

    /// <summary>Validates supplied command parameters against the declared parameter names, scalar types and regex patterns (ADR-0058, decision 4).</summary>
    private static bool TryCheckCommandParameters(DeclaredCommand declared, RunCommandPayload runCmd, out CheckProblem problem)
    {
        problem = default;
        var supplied = runCmd.Parameters ?? new Dictionary<string, string>();
        var byName = declared.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);

        foreach (var name in supplied.Keys)
        {
            if (!byName.ContainsKey(name))
            {
                problem = new CheckProblem("command-parameter-unknown",
                    $"Parameter '{name}' is not declared on command '{declared.Name}'.");
                return false;
            }
        }

        foreach (var param in declared.Parameters)
        {
            if (!supplied.TryGetValue(param.Name, out var value))
            {
                problem = new CheckProblem("command-parameter-missing",
                    $"Required parameter '{param.Name}' of command '{declared.Name}' was not provided.");
                return false;
            }

            var typeValid = param.Type switch
            {
                "Text" => true,
                "Int" => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                "Decimal" => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
                "Bool" => bool.TryParse(value, out _),
                _ => false,
            };
            if (!typeValid)
            {
                problem = new CheckProblem("command-parameter-invalid",
                    $"Parameter '{param.Name}' of command '{declared.Name}' is not a valid {param.Type}.");
                return false;
            }

            try
            {
                // The whole value must match, whether or not the pattern has ^ and $. In .NET, $ also matches before a final line break.
                if (!Regex.IsMatch(value, $@"\A(?:{param.Pattern})\z", RegexOptions.None, TimeSpan.FromMilliseconds(100)))
                {
                    problem = new CheckProblem("command-parameter-pattern",
                        $"Parameter '{param.Name}' of command '{declared.Name}' does not match its declared pattern.");
                    return false;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                problem = new CheckProblem("command-parameter-pattern",
                    $"Parameter '{param.Name}' of command '{declared.Name}' timed out while matching its declared pattern.");
                return false;
            }
        }

        return true;
    }

    private static string ActionFor(string type) => type switch
    {
        CommandTypes.StartExecution => AdmissionActions.StartExecution,
        CommandTypes.CancelExecution => AdmissionActions.CancelExecution,
        CommandTypes.PublishArtifact => AdmissionActions.PublishArtifact,
        CommandTypes.BeginModelCall => AdmissionActions.ModelCall,
        CommandTypes.CompleteModelCall => AdmissionActions.ModelCall,
        CommandTypes.RecordModelCallFailure => AdmissionActions.ModelCall,
        CommandTypes.BeginStep => AdmissionActions.RecordStep,
        CommandTypes.CompleteStep => AdmissionActions.RecordStep,
        CommandTypes.CompleteExecution => AdmissionActions.CompleteExecution,
        CommandTypes.FailExecution => AdmissionActions.FailExecution,
        CommandTypes.RecordBudgetThreshold => AdmissionActions.RecordBudget,
        CommandTypes.SwitchAgentProfile => AdmissionActions.SwitchProfile,
        CommandTypes.Allocate => AdmissionActions.Allocate,
        CommandTypes.InvokeCapability => AdmissionActions.CapabilityInvoke,
        // The rule for a tool decides whether a call is made, never whether the answer that came back is kept (ADR-0064, point 3).
        CommandTypes.BeginCapabilityInvocation => AdmissionActions.RecordStep,
        CommandTypes.CompleteCapabilityInvocation => AdmissionActions.RecordStep,
        CommandTypes.DefineSpace => AdmissionActions.DefineSpace,
        CommandTypes.PostInteraction => AdmissionActions.Message,
        CommandTypes.RecordQualityVerdict => AdmissionActions.QualityVerdict,
        CommandTypes.RecordGateVerdict => AdmissionActions.QualityVerdict,
        CommandTypes.RecordOutcomeVerdict => AdmissionActions.QualityVerdict,
        CommandTypes.RecordArtifactIntegrityFailure => AdmissionActions.FailExecution,
        CommandTypes.ProposeSplit => AdmissionActions.WorkSplit,
        CommandTypes.ProposeRepair => AdmissionActions.WorkRepair,
        CommandTypes.Delegate => AdmissionActions.Delegate,
        CommandTypes.AcceptDelegation => AdmissionActions.Delegate,
        CommandTypes.DelegateExternal => AdmissionActions.Delegate,
        CommandTypes.RecordExternalDelegation => AdmissionActions.RecordStep,
        CommandTypes.RecordToolAnswer => AdmissionActions.RecordStep,
        CommandTypes.AskQuestion => AdmissionActions.Ask,
        CommandTypes.AnswerQuestion => AdmissionActions.Answer,
        CommandTypes.DecideApproval => AdmissionActions.DecideApproval,
        CommandTypes.RunCommand => AdmissionActions.CommandRun,
        CommandTypes.BeginCommandRun => AdmissionActions.RecordStep,
        CommandTypes.CompleteCommandRun => AdmissionActions.RecordStep,
        CommandTypes.SetTimer => AdmissionActions.SetTimer,
        CommandTypes.CancelTimer => AdmissionActions.SetTimer,
        CommandTypes.FireTimer => AdmissionActions.FireTimer,
        _ => type,
    };

    /// <summary>
    /// An open call abandoned after a transport failure once a later turn of the same work item has answered (ADR-0048).
    /// </summary>
    private static bool IsAbandonedFallbackTurn(ExecutionState state, ModelCallJournal call) =>
        call.Content is null
        && call.FailedAttempts > 0
        && state.ModelCalls.Any(other =>
            other.WorkItemName == call.WorkItemName
            && other.Turn > call.Turn
            && other.Content is not null);

    /// <summary>The shape of a delegation, before any state is read (ADR-0051, rule 1).</summary>
    private static bool TryCheckDelegationShape(DelegatePayload delegation, out CheckProblem problem)
    {
        problem = default;
        if (!CheckText(delegation.WorkItemName, "work-item-name", "Work item name", MaxNameLength, out problem)
            || !CheckText(delegation.Delegatee, "delegatee", "Delegatee", MaxNameLength, out problem))
        {
            return false;
        }

        if ((delegation.Handoff ?? []).Any(reference => reference is null))
        {
            problem = new CheckProblem("handoff-malformed", "Each handoff names an artifact of this execution.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// State rules for a delegation (ADR-0051, rules 1 and 6): the execution runs, the work item is open and held by the issuer,
    /// nothing else awaits acceptance on it, the delegatee is another agent, and each handoff names an artifact of the execution.
    /// </summary>
    private static bool TryCheckDelegation(CommandEnvelope command, ExecutionState? visible, DelegatePayload delegation, out CheckProblem problem)
    {
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        var step = visible!.Steps.FirstOrDefault(journal => journal.WorkItemName == delegation.WorkItemName);
        if (step is null || step.Outcome is not null)
        {
            problem = new CheckProblem("delegate-not-open", "A delegation needs an open work item.");
            return false;
        }

        if (step.Agent is null || step.Agent != command.Issuer!.Id.Value)
        {
            problem = new CheckProblem("delegate-not-assignee", "Only the agent working on a work item may delegate it.");
            return false;
        }

        if (delegation.Delegatee == command.Issuer.Id.Value)
        {
            problem = new CheckProblem("delegate-to-self", "A work item cannot be delegated to the agent that already holds it.");
            return false;
        }

        if (visible.PendingDelegationOf(delegation.WorkItemName) is not null)
        {
            problem = new CheckProblem("delegation-pending", "This work item already has a delegation awaiting acceptance.");
            return false;
        }

        if (!HandoffIsKnown(visible, delegation.Handoff))
        {
            problem = new CheckProblem("handoff-not-artifact", "A handoff names an artifact this execution has not published.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// State rules for a hand-over to an external agent (ADR-0055, point 1): the execution runs, the work item is open and held by
    /// the issuer, no other external delegation of it is open, the agent is declared, and its Agent Card is the one deployed.
    /// </summary>
    private bool TryCheckExternalDelegation(CommandEnvelope command, ExecutionState? visible, DelegateExternalPayload external, out CheckProblem problem)
    {
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        var step = visible!.Steps.FirstOrDefault(journal => journal.WorkItemName == external.WorkItemName);
        if (step is null || step.Outcome is not null)
        {
            problem = new CheckProblem("delegate-not-open", "A delegation needs an open work item.");
            return false;
        }

        if (step.Agent is null || step.Agent != command.Issuer!.Id.Value)
        {
            problem = new CheckProblem("delegate-not-assignee", "Only the agent working on a work item may delegate it.");
            return false;
        }

        if (visible.OpenExternalDelegationOf(external.WorkItemName) is not null)
        {
            problem = new CheckProblem("external-delegation-open", "This work item already has an open external delegation.");
            return false;
        }

        if (_catalog.ExternalAgent(external.Agent) is not { } declared)
        {
            problem = new CheckProblem("external-agent-unknown", $"No external agent named '{external.Agent}' is declared in this deployment's agents file.");
            return false;
        }

        if (!string.Equals(declared.CardHash, external.ObservedCardHash, StringComparison.Ordinal))
        {
            problem = new CheckProblem(
                "agent-card-changed",
                $"The Agent Card of '{declared.Name}' has changed since the deployment recorded it: recorded {declared.CardHash}, now {external.ObservedCardHash}. Deploy the application again to accept the new card.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// The moves an external delegation may make (ADR-0055, point 5). Requested goes to Sending, or straight to Failed when it
    /// cannot be sent; Sending to Running, Completed, Failed or Held; Running to Running (a new task state), Completed or Failed.
    /// Held, Completed and Failed are where it ends.
    /// </summary>
    private static bool IsExternalMove(ExternalDelegationStatus from, ExternalDelegationStatus to) => (from, to) switch
    {
        (ExternalDelegationStatus.Requested, ExternalDelegationStatus.Sending or ExternalDelegationStatus.Failed) => true,
        (ExternalDelegationStatus.Sending, ExternalDelegationStatus.Running
            or ExternalDelegationStatus.Completed or ExternalDelegationStatus.Failed or ExternalDelegationStatus.Held) => true,
        (ExternalDelegationStatus.Running, ExternalDelegationStatus.Running or ExternalDelegationStatus.Completed
            or ExternalDelegationStatus.Failed) => true,
        _ => false,
    };

    /// <summary>
    /// State rules for recording an external delegation's progress (ADR-0055, point 5): only the host records it, the work item
    /// has an open external delegation, the move is allowed, and a task id, once recorded, never changes.
    /// </summary>
    private static bool TryCheckExternalProgress(CommandEnvelope command, ExecutionState? visible, RecordExternalDelegationPayload recorded, out CheckProblem problem)
    {
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (command.Issuer!.Origin == CommandOrigin.Agent)
        {
            problem = new CheckProblem("external-record-by-agent", "Only the host records an external delegation's progress.");
            return false;
        }

        if (visible!.OpenExternalDelegationOf(recorded.WorkItemName) is not { } open)
        {
            problem = new CheckProblem("external-delegation-not-open", "This work item has no open external delegation.");
            return false;
        }

        var to = Enum.Parse<ExternalDelegationStatus>(recorded.Status);
        if (!IsExternalMove(open.Status, to))
        {
            problem = new CheckProblem("external-move", $"An external delegation cannot go from {open.Status} to {to}.");
            return false;
        }

        if (to == ExternalDelegationStatus.Running && recorded.TaskId is null && open.TaskId is null)
        {
            problem = new CheckProblem("task-id", "A running external delegation records its task id.");
            return false;
        }

        if (open.TaskId is not null && recorded.TaskId is not null && recorded.TaskId != open.TaskId)
        {
            problem = new CheckProblem("task-id-changed", "An external delegation's task id never changes once recorded.");
            return false;
        }

        return true;
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 71 }
        && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>State rules for an acceptance (ADR-0051, rule 5): the work item has a proposal awaiting acceptance, and the sender is the agent it names.</summary>
    private static bool TryCheckAcceptance(CommandEnvelope command, ExecutionState? visible, AcceptDelegationPayload acceptance, out CheckProblem problem)
    {
        if (!TryCheckRunning(command, visible, out problem))
        {
            return false;
        }

        if (visible!.PendingDelegationOf(acceptance.WorkItemName) is not { } proposal)
        {
            problem = new CheckProblem("delegation-not-proposed", "No delegation of this work item awaits acceptance.");
            return false;
        }

        if (proposal.To != command.Issuer!.Id.Value)
        {
            problem = new CheckProblem("accept-not-delegatee", "Only the agent the work was delegated to may accept it.");
            return false;
        }

        return true;
    }

    private static bool HandoffIsKnown(ExecutionState state, IReadOnlyList<ArtifactReference>? handoff) =>
        (handoff ?? []).All(reference => reference is not null && state.Artifacts.Any(artifact =>
            artifact.WorkItemName == reference.WorkItemName && artifact.Version == reference.Version && artifact.ContentHash == reference.ContentHash));

    private static bool SharesSpace(ExecutionState state, PrincipalId first, PrincipalId second) =>
        (state.Spaces ?? []).Any(space => space.Members.Contains(first.Value) && space.Members.Contains(second.Value));

    /// <summary>
    /// Why a delegation, or the acceptance of one, may not proceed on the autonomy side (ADR-0051, rules 2 to 4), or null when it may.
    /// A new link is also bounded by the smallest depth along its chain (ADR-0005): its delegator's depth and each earlier delegator's.
    /// </summary>
    private (string Rule, string Message)? DelegationRefusal(
        PrincipalId delegator, PrincipalId delegatee, TenantId tenant, ExecutionState visible, IReadOnlyList<DelegationLink> chain, bool newLink)
    {
        if (newLink)
        {
            var own = _catalog.DelegateDepthFor(delegator);
            if (own == 0)
            {
                return ("delegate-denied", "The agent's autonomy allows no delegation depth.");
            }

            var allowed = chain.Select(link => _catalog.DelegateDepthFor(new PrincipalId(link.From))).Append(own).Min();
            var depth = chain.Count + 1;
            if (depth > allowed)
            {
                return ("delegate-too-deep", $"The delegation would make a chain of depth {depth}; the smallest depth along it is {allowed}.");
            }
        }

        if (!SharesSpace(visible, delegator, delegatee))
        {
            return ("delegate-outside-space", "The delegatee must be a member of a collaboration space that the delegator is in.");
        }

        return _catalog.WidensAuthority(tenant, delegator, delegatee, _clock.GetUtcNow())
            ? ("widens-authority", "The delegatee would hold authority that the delegator does not have for this work.")
            : null;
    }

    private readonly record struct CheckProblem(string Rule, string Message);
}
