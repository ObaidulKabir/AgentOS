using AgentOS.Abstractions;
using AgentOS.Agent.Quality;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Sandbox;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Agent;

/// <summary>One declared work item plus the text and pinned offering a local run will use.</summary>
/// <param name="FallbackOfferings">
/// Offerings to try, in order, after a transport failure on <see cref="PinnedOfferingId"/> (ADR-0048).
/// </param>
/// <param name="WithApplicationInput">True when <paramref name="InputText"/> holds the application's input beside the versions in <paramref name="Inputs"/>.</param>
/// <param name="Result">How the final answer is checked against its declared type (ADR-0065). Null for a result that is plain text, which is published as it is.</param>
/// <param name="AgentLimitUsd">
/// The assignee's spend limit on this work item (ADR-0067). Each of its calls then reserves <paramref name="ReserveUsd"/> or what is left of
/// the limit, whichever is less. Null when there is no limit, or when the reservation was given explicitly. Gate judges are not affected.
/// </param>
/// <param name="MoneyLimitUsd">The application's money limit (ADR-0069), which bounds what each call reserves, judges included. Null when there is none, or when the reservation was given explicitly.</param>
/// <param name="Running">The other work of this run, whose calls may give money back. Without it, no call waits.</param>
public sealed record WorkStep(
    string ApplicationName,
    string WorkItemName,
    string Assignee,
    string Instruction,
    string InputText,
    string ArtifactType,
    string PinnedOfferingId,
    decimal? ReserveUsd = null,
    IReadOnlyList<string>? Tools = null,
    GateDefinition? Gate = null,
    IReadOnlyList<ArtifactReference>? Inputs = null,
    string? Space = null,
    bool MaySplit = false,
    IReadOnlyList<string>? FallbackOfferings = null,
    IReadOnlyDictionary<string, long>? OutputLimits = null,
    bool MayAsk = false,
    IReadOnlyList<RunnableCommand>? Commands = null,
    bool WithApplicationInput = false,
    DeclaredAnswer? Result = null,
    decimal? AgentLimitUsd = null,
    decimal? MoneyLimitUsd = null,
    RunningWork? Running = null);

/// <summary>
/// The command that opens the execution. Every run re-sends it with the same key, which the
/// kernel deduplicates, so a run learns the execution's current state without a second start.
/// An execution started by someone else (a REST caller) is joined by re-sending their command.
/// </summary>
public sealed record ExecutionStart(Principal Issuer, string IdempotencyKey, string CommandId)
{
    public static ExecutionStart By(Principal issuer, ExecutionId executionId) =>
        new(issuer, "start:" + executionId.Value, "start-" + executionId.Value);
}

/// <summary>
/// <see cref="State"/> is the execution after this run's last admitted command.
/// <see cref="Rejection"/> is the admission decision that stopped the run, when a command was
/// refused; it is null when the run stopped for another reason, such as a failed model call.
/// </summary>
/// <summary>
/// <see cref="ModelCallGaveUp"/> is true when the work item's model call has used up its failed
/// attempts: it will never answer, so the execution cannot finish.
/// <see cref="QuestionPending"/> and <see cref="ApprovalPending"/> are true when the step waits for a person: it has not failed, and it goes
/// on when it is run again after the answer, the decision or the deadline (ADR-0056, ADR-0064).
/// </summary>
public sealed record LocalRunResult(
    bool Completed,
    AdmissionResult Start,
    AdmissionResult? Publish,
    InferenceResponse? Inference,
    string? Failure,
    ExecutionState? State = null,
    AdmissionResult? Rejection = null,
    bool ModelCallGaveUp = false,
    bool Infeasible = false,
    bool IntegrityFailed = false,
    bool SplitPending = false,
    bool QuestionPending = false,
    bool ApprovalPending = false);

/// <summary>
/// The T0 reasoning loop for one work item. It admits a step, journals the model call before
/// sending it, publishes the response, and then completes the step. The kernel never calls the
/// gateway. A later run continues the open step and reuses a journaled response (ADR-0014).
/// Several loops may run on one execution at once; each command is sent through
/// <see cref="CommandSender"/>, which retries a lost revision race.
/// </summary>
public sealed partial class StandardLoop
{
    /// <summary>How many failed attempts a model call gets before the loop stops trying it.</summary>
    public const int DefaultMaxFailedAttempts = 3;

    private readonly CommandSender _sender;
    private readonly IInferenceGateway _gateway;
    private readonly int _maxFailedAttempts;
    private readonly ToolCatalog? _tools;
    private readonly IModelOutputRelay? _output;
    private readonly TimeProvider _clock;
    private readonly AdmissionPipeline _pipeline;
    private readonly ICommandSandbox? _sandbox;

    /// <param name="output">Where an agent's model text goes as it is written, for readers (ADR-0057). Without one, calls do not stream.</param>
    /// <param name="clock">The clock that paces batches of model text; the system clock by default.</param>
    /// <param name="sandbox">Where declared commands run (ADR-0058). Without one, no command is offered and none runs.</param>
    public StandardLoop(
        AdmissionPipeline pipeline, IInferenceGateway gateway, int maxFailedAttempts = DefaultMaxFailedAttempts, ToolCatalog? tools = null,
        IModelOutputRelay? output = null, TimeProvider? clock = null, ICommandSandbox? sandbox = null)
    {
        _sandbox = sandbox;
        _pipeline = pipeline;
        _sender = new CommandSender(pipeline ?? throw new ArgumentNullException(nameof(pipeline)));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFailedAttempts, 1);
        _maxFailedAttempts = maxFailedAttempts;
        _tools = tools;
        _output = output;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// One plain model call of an agent. With a relay, its text goes to readers in batches as it is written, and a broken attempt is
    /// reset; the response returned is the complete one, journaled exactly as without streaming (ADR-0057, decisions 1 and 6).
    /// </summary>
    private async Task<InferenceResponse> CallGatewayAsync(ModelCallRef call, InferenceRequest request, CancellationToken cancellationToken)
    {
        if (_output is null)
        {
            return await _gateway.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        }

        using var batcher = new ModelOutputBatcher(_output, call, _clock);
        var response = await _gateway.StreamAsync(request, batcher.Add, cancellationToken).ConfigureAwait(false);
        batcher.Finish();
        return response;
    }

    /// <summary>One tool turn of an agent, streamed to readers like <see cref="CallGatewayAsync"/>. Only text content streams.</summary>
    private async Task<TurnResponse> CallTurnGatewayAsync(ModelCallRef call, TurnRequest request, CancellationToken cancellationToken)
    {
        if (_output is null)
        {
            return await _gateway.CompleteTurnAsync(request, cancellationToken).ConfigureAwait(false);
        }

        using var batcher = new ModelOutputBatcher(_output, call, _clock);
        var response = await _gateway.StreamTurnAsync(request, batcher.Add, cancellationToken).ConfigureAwait(false);
        batcher.Finish();
        return response;
    }

    /// <summary>Test seam. Runs after the response is journaled and before the artifact is published.</summary>
    public Action? BeforePublish { get; set; }

    /// <summary>Test seam. Runs after the artifact is published and before the step is completed.</summary>
    public Action? BeforeStepComplete { get; set; }

    /// <param name="issuer">The runtime's own principal; it opens and closes steps.</param>
    /// <param name="opening">The start command to re-send; by default the run starts the execution as <paramref name="issuer"/>.</param>
    public async Task<LocalRunResult> RunAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        WorkStep step,
        ExecutionStart? opening = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(step);

        opening ??= ExecutionStart.By(issuer, executionId);
        var start = await SubmitAsync(tenant, opening.Issuer, executionId, correlationId,
            commandId: opening.CommandId,
            key: opening.IdempotencyKey,
            type: CommandTypes.StartExecution,
            revision: null,
            payload: new StartExecutionPayload(step.ApplicationName, step.InputText),
            cancellationToken).ConfigureAwait(false);

        if (!start.Accepted || start.State is null)
        {
            return new LocalRunResult(false, start, null, null, start.Message, Rejection: start);
        }

        var state = start.State;
        var journalStep = state.Steps.FirstOrDefault(s => s.WorkItemName == step.WorkItemName);
        if (journalStep?.Outcome is not null)
        {
            var done = state.Artifacts.FirstOrDefault(a => a.WorkItemName == step.WorkItemName);
            if (done is null)
            {
                return new LocalRunResult(false, start, null, null, "The step completed without an artifact.");
            }

            return new LocalRunResult(true, start, null, new InferenceResponse(done.OfferingId, done.Content), null, state);
        }

        if (state.Phase.IsTerminal())
        {
            // Nothing can change a finished execution, so send nothing rather than collect rejections.
            return new LocalRunResult(false, start, null, null, $"The execution is {state.Phase}.", state);
        }

        step = await WithDeclaredTypeAsync(step, executionId, began: journalStep is not null, cancellationToken).ConfigureAwait(false);
        if (journalStep is null)
        {
            var opened = await SubmitAsync(tenant, issuer, executionId, correlationId,
                commandId: CommandIdFor("begin-step", executionId, step.WorkItemName),
                key: "begin:step:" + executionId.Value + ":" + step.WorkItemName,
                type: CommandTypes.BeginStep,
                revision: state.Revision,
                payload: new BeginStepPayload(step.WorkItemName, 1, step.Inputs, step.Assignee, step.WithApplicationInput, ChecksResult: step.Result is not null),
                cancellationToken).ConfigureAwait(false);
            if (!opened.Accepted || opened.State is null)
            {
                return new LocalRunResult(false, start, null, null, opened.Message, Rejection: opened);
            }

            state = opened.State;
        }

        var artifact = state.Artifacts.FirstOrDefault(a => a.WorkItemName == step.WorkItemName);
        InferenceResponse inference;
        AdmissionResult? publish = null;
        if (artifact is not null)
        {
            inference = new InferenceResponse(artifact.OfferingId, artifact.Content);
        }
        else
        {
            var agent = new Principal(new PrincipalId(step.Assignee), CommandOrigin.Agent);
            // A step whose journal holds tool requests stays on the turn path, even when none of its tools is offered any more: a rule may
            // have changed since, and those requests still need an answer. So does a step with an answered call: what follows it is a check, a
            // judgement or a new try, and a new try that a stopped run left open is sent with the conversation it belongs to.
            var takesTurns = TakesTurns(step) || state.ModelCalls.Any(call => call.WorkItemName == step.WorkItemName && (call.Content is not null || call.ToolRequests is { Count: > 0 }));
            var (called, response, failed) = takesTurns
                ? await CallTurnsAsync(start, tenant, agent, issuer, executionId, correlationId, step, state, cancellationToken).ConfigureAwait(false)
                : await CallModelAsync(start, tenant, agent, executionId, correlationId, step, state, cancellationToken).ConfigureAwait(false);
            // A plain answer is checked, judged and asked again on the turn path, which reads it from the journal (ADR-0044, ADR-0065).
            if (failed is null && called is not null && response is not null && (step.Gate is not null || step.Result is not null) && !takesTurns)
            {
                (called, response, failed) = await CallTurnsAsync(start, tenant, agent, issuer, executionId, correlationId, step, called!, cancellationToken).ConfigureAwait(false);
            }

            if (failed is not null || called is null || response is null)
            {
                return failed ?? new LocalRunResult(false, start, null, null, "The model call did not finish.");
            }

            state = called;
            // The answer passed its check (CheckResultAsync), so checking it again gives what to publish: one fixed way of writing it, with the declared fields only.
            inference = step.Result is null ? response : response with { Content = step.Result.Type.Check(response.Content).Published! };
            BeforePublish?.Invoke();
            publish = await SubmitAsync(tenant, agent, executionId, correlationId,
                commandId: CommandIdFor("publish", executionId, step.WorkItemName),
                key: "publish:" + executionId.Value + ":" + step.WorkItemName,
                type: CommandTypes.PublishArtifact,
                revision: state.Revision,
                payload: new PublishArtifactPayload(
                    step.WorkItemName, step.ArtifactType, inference.OfferingId, inference.Content, Format: step.Result?.Type.IsJson == true ? ArtifactFormats.Json : null),
                cancellationToken).ConfigureAwait(false);
            if (!publish.Accepted || publish.State is null)
            {
                return new LocalRunResult(false, start, publish, inference, publish.Message, Rejection: publish);
            }

            state = publish.State;
        }

        BeforeStepComplete?.Invoke();
        var closed = await SubmitAsync(tenant, issuer, executionId, correlationId,
            commandId: CommandIdFor("complete-step", executionId, step.WorkItemName),
            key: "complete:step:" + executionId.Value + ":" + step.WorkItemName,
            type: CommandTypes.CompleteStep,
            revision: state.Revision,
            payload: new CompleteStepPayload(step.WorkItemName),
            cancellationToken).ConfigureAwait(false);
        return closed.Accepted
            ? new LocalRunResult(true, start, publish, inference, null, closed.State)
            : new LocalRunResult(false, start, publish, inference, closed.Message, closed.State, closed);
    }

    private async Task<(ExecutionState? State, InferenceResponse? Response, LocalRunResult? Failed)> CallModelAsync(
        AdmissionResult start,
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        WorkStep step,
        ExecutionState state,
        CancellationToken cancellationToken)
    {
        var chain = OfferingChain(step);
        var journal = state.ModelCallOf(step.WorkItemName);
        if (journal is null)
        {
            var begun = await BeginCallAsync(
                start, tenant, issuer, executionId, correlationId, step, state,
                offeringId: step.PinnedOfferingId, turn: 1, fallbackFrom: null, fallbackReason: null, cancellationToken).ConfigureAwait(false);
            if (begun.Failed is not null)
            {
                return (null, null, begun.Failed);
            }

            state = begun.State!;
            journal = state.ModelCallOf(step.WorkItemName);
        }

        if (journal is null || !chain.Contains(journal.OfferingId, StringComparer.Ordinal))
        {
            return (null, null, new LocalRunResult(false, start, null, null, "The journaled model call does not match this run."));
        }

        while (true)
        {
            journal = state.ModelCallOf(step.WorkItemName)!;
            if (journal.Content is not null)
            {
                return (state, new InferenceResponse(journal.OfferingId, journal.Content), null);
            }

            // Also after a crash between recording the last failed attempt and failing the execution.
            if (journal.FailedAttempts >= _maxFailedAttempts)
            {
                var next = NextFallback(chain, journal.OfferingId);
                if (next is null)
                {
                    return (null, null, GaveUp(start, journal, state));
                }

                var moved = await BeginCallAsync(
                    start, tenant, issuer, executionId, correlationId, step, state,
                    offeringId: next, turn: journal.Turn + 1, fallbackFrom: journal.OfferingId,
                    fallbackReason: Shorten(journal.LastFailure ?? "The previous offering used up its failed attempts."),
                    cancellationToken).ConfigureAwait(false);
                if (moved.Failed is not null)
                {
                    return (null, null, moved.Failed);
                }

                state = moved.State!;
                continue;
            }

            InferenceResponse inference;
            try
            {
                inference = await CallGatewayAsync(
                    new ModelCallRef(executionId, step.WorkItemName, journal.IdempotencyKey, journal.FailedAttempts + 1),
                    new InferenceRequest(journal.OfferingId, step.WorkItemName, step.Instruction, InputOf(step, state), journal.IdempotencyKey),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InferenceException ex)
            {
                var attempt = journal.FailedAttempts + 1;
                var callKey = journal.IdempotencyKey;
                var recorded = await SubmitAsync(tenant, issuer, executionId, correlationId,
                    commandId: CommandIdFor("model-call-failure-" + journal.Turn + "-" + attempt, executionId, step.WorkItemName),
                    key: "fail:" + callKey + ":" + attempt,
                    type: CommandTypes.RecordModelCallFailure,
                    revision: state.Revision,
                    payload: new RecordModelCallFailurePayload(step.WorkItemName, journal.OfferingId, attempt, Shorten(ex.Message)),
                    cancellationToken).ConfigureAwait(false);
                if (!recorded.Accepted || recorded.State is null)
                {
                    return (null, null, new LocalRunResult(false, start, null, null, ex.Message, Rejection: recorded));
                }

                state = recorded.State;
                journal = state.ModelCallOf(step.WorkItemName)!;
                if (ex.IsTransportFailure && NextFallback(chain, journal.OfferingId) is { } fallback)
                {
                    var moved = await BeginCallAsync(
                        start, tenant, issuer, executionId, correlationId, step, state,
                        offeringId: fallback, turn: journal.Turn + 1, fallbackFrom: journal.OfferingId,
                        fallbackReason: Shorten(ex.Message), cancellationToken).ConfigureAwait(false);
                    if (moved.Failed is not null)
                    {
                        return (null, null, moved.Failed);
                    }

                    state = moved.State!;
                    continue;
                }

                return (null, null, journal.FailedAttempts >= _maxFailedAttempts
                    ? GaveUp(start, journal, state)
                    : new LocalRunResult(false, start, null, null, ex.Message, state));
            }

            if (inference.OfferingId != journal.OfferingId)
            {
                return (null, null, new LocalRunResult(false, start, null, inference, "The gateway answered with a different offering than the one journaled for this call."));
            }

            var completed = await SubmitAsync(tenant, issuer, executionId, correlationId,
                commandId: CommandIdFor("complete-model-call-" + journal.Turn, executionId, step.WorkItemName),
                key: "complete:" + journal.IdempotencyKey,
                type: CommandTypes.CompleteModelCall,
                revision: state.Revision,
                payload: new CompleteModelCallPayload(step.WorkItemName, inference.OfferingId, inference.Content, inference.CostUsd, ActualTokens: TokenReservation.Used(inference.InputTokens, inference.OutputTokens)),
                cancellationToken).ConfigureAwait(false);
            if (!completed.Accepted || completed.State is null)
            {
                return (null, null, new LocalRunResult(false, start, null, inference, completed.Message, Rejection: completed));
            }

            return (completed.State, inference, null);
        }
    }

    private async Task<(ExecutionState? State, LocalRunResult? Failed)> BeginCallAsync(
        AdmissionResult start,
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        WorkStep step,
        ExecutionState state,
        string offeringId,
        int turn,
        string? fallbackFrom,
        string? fallbackReason,
        CancellationToken cancellationToken)
    {
        var callKey = "model:" + executionId.Value + ":" + step.WorkItemName + ":turn:" + turn;
        var payload = new BeginModelCallPayload(
            step.WorkItemName, offeringId, callKey, ReserveUsd: null, turn,
            Inputs: step.Inputs, Reads: ReadsOf(step, state),
            FallbackFrom: fallbackFrom, FallbackReason: fallbackReason,
            ReserveTokens: ReserveTokensFor(step, state, offeringId));
        var begun = await BeginWithMoneyAsync(MoneyFor(step, issuer, turn), state, (current, reserve) => CommandFor(
            tenant, issuer, executionId, correlationId,
            commandId: CommandIdFor("begin-model-call-" + turn, executionId, step.WorkItemName),
            key: "begin:" + callKey,
            type: CommandTypes.BeginModelCall,
            revision: current.Revision,
            payload: payload with { ReserveUsd = reserve }), cancellationToken).ConfigureAwait(false);
        if (!begun.Accepted || begun.State is null)
        {
            return (null, new LocalRunResult(false, start, null, null, begun.Message, Rejection: begun));
        }

        return (begun.State, null);
    }

    /// <summary>
    /// Reserves the request text plus the offering's maximum output. A missing output limit reserves nothing,
    /// which a token budget then refuses (ADR-0007).
    /// </summary>
    private static long? ReserveTokensFor(WorkStep step, ExecutionState state, string offeringId) =>
        ReserveTokensFor(step.OutputLimits, offeringId, step.Instruction + "\n" + InputOf(step, state));

    private static long? ReserveTokensFor(IReadOnlyDictionary<string, long>? limits, string offeringId, string request)
    {
        long? max = limits is not null && limits.TryGetValue(offeringId, out var output) ? output : null;
        return TokenReservation.WorstCase(request, max);
    }

    /// <summary>The pinned offering, then each distinct fallback id (ADR-0048).</summary>
    public static IReadOnlyList<string> OfferingChain(WorkStep step)
    {
        var chain = new List<string> { step.PinnedOfferingId };
        foreach (var next in step.FallbackOfferings ?? [])
        {
            if (!string.IsNullOrWhiteSpace(next) && !chain.Contains(next, StringComparer.Ordinal))
            {
                chain.Add(next);
            }
        }

        return chain;
    }

    private static string? NextFallback(IReadOnlyList<string> chain, string current)
    {
        var index = -1;
        for (var i = 0; i < chain.Count; i++)
        {
            if (string.Equals(chain[i], current, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        return index >= 0 && index + 1 < chain.Count ? chain[index + 1] : null;
    }

    private static LocalRunResult GaveUp(AdmissionResult start, ModelCallJournal call, ExecutionState state) =>
        new(false, start, null, null,
            Shorten($"The model call for '{call.WorkItemName}' failed {call.FailedAttempts} times on offering '{call.OfferingId}'; the last failure: {call.LastFailure}"),
            state,
            ModelCallGaveUp: true);

    /// <summary>Fits a failure into a reason admission accepts.</summary>
    public static string Shorten(string text) =>
        text.Length <= AdmissionPipeline.MaxReasonLength ? text : text[..(AdmissionPipeline.MaxReasonLength - 1)] + "…";

    private static string CommandIdFor(string action, ExecutionId executionId, string workItemName) =>
        action + "-" + executionId.Value + "-" + workItemName;

    private Task<AdmissionResult> SubmitAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        string commandId,
        string key,
        string type,
        long? revision,
        CommandPayload payload,
        CancellationToken cancellationToken) =>
        _sender.SendAsync(CommandFor(tenant, issuer, executionId, correlationId, commandId, key, type, revision, payload), cancellationToken);

    private static CommandEnvelope CommandFor(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        string commandId,
        string key,
        string type,
        long? revision,
        CommandPayload payload) =>
        new(
            new CommandId(commandId),
            key,
            type,
            TypeVersion: 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value),
            revision,
            issuer,
            tenant,
            executionId,
            correlationId,
            null,
            payload);
}
