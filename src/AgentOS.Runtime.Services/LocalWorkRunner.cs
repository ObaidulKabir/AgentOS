using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.EventFabric;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Sandbox;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Runs declared work through <see cref="StandardLoop"/>. Kept here so local hosts share one
/// entry point. The kernel never calls the gateway.
/// </summary>
public sealed class LocalWorkRunner
{
    private readonly StandardLoop _loop;
    private readonly CommandSender _sender;
    private readonly AdmissionPipeline _pipeline;
    private readonly ToolCatalog? _tools;
    private readonly ICommandSandbox? _sandbox;

    /// <param name="maxFailedAttempts">Failed attempts a model call gets, counted across runs, before the execution fails.</param>
    /// <param name="tools">The tools this run can call. A step offers the model only the ones its agent uses (AOL <c>uses</c>).</param>
    /// <param name="output">Where agents' model text goes as it is written, for readers (ADR-0057). Without one, calls do not stream.</param>
    /// <param name="clock">The clock that paces batches of model text.</param>
    /// <param name="sandbox">Where declared commands run (ADR-0058). Without one, no command is offered and none runs.</param>
    public LocalWorkRunner(
        AdmissionPipeline pipeline, IInferenceGateway gateway, int maxFailedAttempts = StandardLoop.DefaultMaxFailedAttempts, ToolCatalog? tools = null,
        IModelOutputRelay? output = null, TimeProvider? clock = null, ICommandSandbox? sandbox = null)
    {
        _loop = new StandardLoop(pipeline, gateway, maxFailedAttempts, tools, output, clock, sandbox);
        _sandbox = sandbox;
        _tools = tools;
        _sender = new CommandSender(pipeline);
        _pipeline = pipeline;
    }

    /// <summary>Test seam. Runs after the response is journaled and before the artifact is published.</summary>
    public Action? BeforePublish
    {
        get => _loop.BeforePublish;
        set => _loop.BeforePublish = value;
    }

    /// <summary>Test seam. Runs after the artifact is published and before the step is completed.</summary>
    public Action? BeforeStepComplete
    {
        get => _loop.BeforeStepComplete;
        set => _loop.BeforeStepComplete = value;
    }

    public Task<LocalRunResult> RunAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep step, CancellationToken cancellationToken = default) =>
        RunWithSplitsAsync(tenant, issuer, executionId, correlationId, step, step.InputText, null, cancellationToken);

    /// <summary>
    /// Runs every work item of <paramref name="plan"/> on one execution, then completes the
    /// execution. Each item starts as soon as the items it depends on have published, so items
    /// that do not depend on each other run concurrently. An item receives every input its
    /// arguments name, as <see cref="WorkInputs"/> describes. A completed item is not run
    /// again (ADR-0014). The plan must list every dependency before the items that need it.
    /// The result is the first failure in plan order, or the last item's result once the
    /// execution is completed. When that failure is a governance rejection, or a model call that
    /// has used up its failed attempts, the execution can never finish, so it is failed; any other
    /// failure, such as a model call that did not return this time, leaves it running for a later
    /// run to resume. <paramref name="opening"/> joins an
    /// execution someone else started; by default the run starts it as <paramref name="issuer"/>.
    /// <paramref name="applicationInput"/> is stored when this run starts the execution; a run
    /// that resumes one uses the stored input instead, so an execution never mixes two inputs.
    /// <paramref name="wallTime"/> is how long the execution may take, counted from its start and not from this run. A durable
    /// timer holds the deadline; when it fires, the execution fails and this run stops without waiting for an open call (ADR-0050).
    /// <paramref name="outcome"/> is recorded when this run starts the execution. When it has a contract, the outcome is judged after the
    /// last work item, and the execution completes only when it passed (ADR-0063). One that did not pass, or could not be judged, ends
    /// the execution as failed.
    /// </summary>
    public async Task<LocalRunResult> RunPlanAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        IReadOnlyList<PlannedWork> plan,
        string applicationInput,
        ExecutionStart? opening = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ProfileSwitch>? thresholdSwitches = null,
        ModelSelection? selection = null,
        IReadOnlyList<SpaceDefinition>? spaces = null,
        IReadOnlyList<CompiledReaction>? reactions = null,
        TimeSpan? wallTime = null,
        OutcomeCheck? outcome = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Count == 0)
        {
            throw new ArgumentException("A plan needs at least one work item.", nameof(plan));
        }

        var inPlan = plan.Select(item => item.WorkItemName).ToHashSet(StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in plan)
        {
            var later = item.DependsOn.FirstOrDefault(name => inPlan.Contains(name) && !listed.Contains(name));
            if (later is not null)
            {
                throw new ArgumentException($"'{item.WorkItemName}' depends on '{later}', which the plan lists later.", nameof(plan));
            }

            listed.Add(item.WorkItemName);
        }

        opening ??= ExecutionStart.By(issuer, executionId);
        var start = await _sender.SendAsync(new CommandEnvelope(
            new CommandId(opening.CommandId),
            opening.IdempotencyKey,
            CommandTypes.StartExecution,
            TypeVersion: 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value),
            null,
            opening.Issuer,
            tenant,
            executionId,
            correlationId,
            null,
            new StartExecutionPayload(plan[0].ApplicationName, applicationInput, Outcome: outcome?.Declaration)), cancellationToken).ConfigureAwait(false);
        if (!start.Accepted || start.State is null)
        {
            return new LocalRunResult(false, start, null, null, start.Message, start.State, start);
        }

        var opened = await SetDeadlineAsync(tenant, issuer, executionId, correlationId, start, wallTime, cancellationToken).ConfigureAwait(false);
        if (!opened.Accepted || opened.State is null)
        {
            return new LocalRunResult(false, start, null, null, opened.Message, opened.State, opened);
        }

        start = start with { State = opened.State };
        Task<LocalRunResult> Work(CancellationToken token) => RunStartedAsync(
            tenant, issuer, executionId, correlationId, plan, inPlan, start, opening, thresholdSwitches, selection, spaces, reactions, outcome, token);
        if (opened.State.Phase != ExecutionPhase.Running || opened.State.TimerNamed(DeadlineTimer) is not { Status: TimerStatus.Set } deadline)
        {
            return await Work(cancellationToken).ConfigureAwait(false);
        }

        // A deadline that passed while no run was on the execution fires before any work starts.
        LocalRunResult? ran = null;
        if (deadline.DueAt > _pipeline.Clock.GetUtcNow()
            || !await FireAsync(tenant, issuer, executionId, correlationId, deadline, cancellationToken).ConfigureAwait(false))
        {
            using var working = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var watch = WatchAsync(tenant, issuer, executionId, correlationId, deadline, watching.Token);
            var work = Work(working.Token);
            try
            {
                if (await Task.WhenAny(work, watch).ConfigureAwait(false) == watch && watch is { IsCompletedSuccessfully: true, Result: true })
                {
                    await working.CancelAsync().ConfigureAwait(false);
                }

                ran = await work.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (working.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Only the fired deadline cancels the work alone.
            }
            finally
            {
                await watching.CancelAsync().ConfigureAwait(false);
                await ((Task)watch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        var late = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
        if (ran is not null && late?.TimerNamed(DeadlineTimer) is not { Status: TimerStatus.Fired })
        {
            return ran;
        }

        if (late is not null && EffectiveReactions(reactions, thresholdSwitches) is { Count: > 0 } afterwards)
        {
            late = (await new ReactionDispatcher(_pipeline, plan[0].ApplicationName, afterwards)
                .DispatchAsync(tenant, executionId, correlationId, late, cancellationToken).ConfigureAwait(false)).State;
        }

        return new LocalRunResult(false, start, null, null, AdmissionPipeline.DeadlineReason(deadline), late);
    }

    /// <summary>The name of the timer that holds an execution's <c>wallTime</c> budget.</summary>
    public const string DeadlineTimer = "deadline";

    /// <summary>A longer wait is taken in parts, because one delay cannot be as long as a deadline can.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(1);

    /// <summary>
    /// Sets the execution's deadline when it has none, counted from its start event, so a run that resumes it gets no more time.
    /// Returns <paramref name="start"/> when there is nothing to set.
    /// </summary>
    private async Task<AdmissionResult> SetDeadlineAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, AdmissionResult start, TimeSpan? wallTime, CancellationToken cancellationToken)
    {
        if (wallTime is not { } allowed || start.State is not { Phase: ExecutionPhase.Running } state || state.TimerNamed(DeadlineTimer) is not null)
        {
            return start;
        }

        var started = (await _pipeline.ExecutionEventsAsync(executionId, cancellationToken: cancellationToken).ConfigureAwait(false))[0].OccurredAt;
        var due = allowed < DateTimeOffset.MaxValue - started ? started + allowed : DateTimeOffset.MaxValue;
        return await _sender.SendAsync(
            TimerService.Set(tenant, issuer, executionId, correlationId, new DurableTimer(DeadlineTimer, TimerPurposes.Deadline, due), state.Revision),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fires a due timer. True when it has fired, here or on another host.</summary>
    private async Task<bool> FireAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, DurableTimer timer, CancellationToken cancellationToken)
    {
        var state = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
        if (state?.TimerNamed(timer.Name) is { Status: TimerStatus.Set } && state.Phase == ExecutionPhase.Running)
        {
            var fired = await _sender.SendAsync(TimerService.Fire(tenant, issuer, executionId, correlationId, timer.Name, state.Revision), cancellationToken).ConfigureAwait(false);
            state = fired.State ?? state;
        }

        return state?.TimerNamed(timer.Name) is { Status: TimerStatus.Fired };
    }

    /// <summary>
    /// Waits until a timer is due and fires it. The wait is only this host's alarm: the timer is in the store, so a run that
    /// stops before then loses nothing. It ends only when the timer has fired or the run has.
    /// </summary>
    private async Task<bool> WatchAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, DurableTimer timer, CancellationToken cancellationToken)
    {
        while (true)
        {
            var left = timer.DueAt - _pipeline.Clock.GetUtcNow();
            if (left > TimeSpan.Zero)
            {
                // A delay may end a little early, so the time is read again after it.
                await Task.Delay(left < LongestWait ? left + TimeSpan.FromMilliseconds(1) : LongestWait, _pipeline.Clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                if (await FireAsync(tenant, issuer, executionId, correlationId, timer, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A store that cannot be reached now is tried again; the work reports the same trouble itself.
            }

            await Task.Delay(TimeSpan.FromSeconds(1), _pipeline.Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs the plan on an execution that has started, as <see cref="RunPlanAsync"/> describes.</summary>
    private async Task<LocalRunResult> RunStartedAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        IReadOnlyList<PlannedWork> plan,
        HashSet<string> inPlan,
        AdmissionResult start,
        ExecutionStart opening,
        IReadOnlyList<ProfileSwitch>? thresholdSwitches,
        ModelSelection? selection,
        IReadOnlyList<SpaceDefinition>? spaces,
        IReadOnlyList<CompiledReaction>? reactions,
        OutcomeCheck? outcome,
        CancellationToken cancellationToken)
    {
        // Each declared space is defined once, after the start, by the runtime (ADR-0042).
        var defined = start.State!;
        foreach (var space in spaces ?? [])
        {
            if (defined.SpaceNamed(space.Name) is not null)
            {
                continue;
            }

            var definition = await _sender.SendAsync(new CommandEnvelope(
                new CommandId("define-space-" + space.Name),
                "define:" + executionId.Value + ":" + space.Name,
                CommandTypes.DefineSpace,
                TypeVersion: 1,
                new SubjectRef(SubjectKinds.Execution, executionId.Value),
                defined.Revision,
                issuer,
                tenant,
                executionId,
                correlationId,
                null,
                new DefineSpacePayload(space.Name, space.Pattern, space.Members)), cancellationToken).ConfigureAwait(false);
            if (!definition.Accepted || definition.State is null)
            {
                return new LocalRunResult(false, start, null, null, definition.Message, definition.State, definition);
            }

            defined = definition.State;
        }

        var effectiveReactions = EffectiveReactions(reactions, thresholdSwitches);
        var dispatcher = effectiveReactions.Count > 0
            ? new ReactionDispatcher(_pipeline, plan[0].ApplicationName, effectiveReactions)
            : null;
        if (dispatcher is not null)
        {
            var initial = await dispatcher.DispatchAsync(tenant, executionId, correlationId, defined, cancellationToken).ConfigureAwait(false);
            defined = initial.State;
            if (defined.Phase == ExecutionPhase.Cancelled)
            {
                return new LocalRunResult(false, start, null, null, "Execution was cancelled by a reaction.", defined);
            }
        }

        // Every item counts as running from here on, so none is overlooked because its task has not started yet.
        var running = new RunningWork(plan.Select(item => item.WorkItemName));
        async Task<LocalRunResult> RunItemAsync(PlannedWork item, IReadOnlyList<(string Name, Task<LocalRunResult> Run)> dependencies, string? spaceName)
        {
            try
            {
                return await RunWhenReadyAsync(
                    tenant, issuer, executionId, correlationId, item, dependencies, start, defined, opening, dispatcher, selection, running, cancellationToken, spaceName).ConfigureAwait(false);
            }
            finally
            {
                running.Ended(item.WorkItemName);
            }
        }

        var runs = new Dictionary<string, Task<LocalRunResult>>(StringComparer.Ordinal);
        foreach (var item in plan)
        {
            var dependencies = item.DependsOn.Where(inPlan.Contains).Select(name => (name, runs[name])).ToList();
            var spaceName = (spaces ?? []).FirstOrDefault(space => space.Members.Contains(item.Assignee))?.Name;

            // Task.Run so a root item does not run to completion here before its siblings start.
            runs[item.WorkItemName] = Task.Run(() => RunItemAsync(item, dependencies, spaceName), cancellationToken);
        }

        var results = await Task.WhenAll(plan.Select(item => runs[item.WorkItemName])).ConfigureAwait(false);
        var current = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
        var revision = Math.Max(current?.Revision ?? 0, results.Max(result => result.State?.Revision ?? 0));
        var byItem = plan.Select((item, index) => (item.WorkItemName, Result: results[index])).ToArray();

        if (current?.Phase == ExecutionPhase.Cancelled)
        {
            return new LocalRunResult(false, start, null, null, "Execution was cancelled.", current);
        }

        async Task<LocalRunResult> FailAsync(LocalRunResult result, string reason, long at)
        {
            var failed = await _sender.SendAsync(ExecutionCommand(
                tenant, issuer, executionId, correlationId, "fail", CommandTypes.FailExecution, at,
                new FailExecutionPayload(reason)), cancellationToken).ConfigureAwait(false);
            var finalState = failed.State is not null && dispatcher is not null
                ? (await dispatcher.DispatchAsync(tenant, executionId, correlationId, failed.State, cancellationToken).ConfigureAwait(false)).State
                : failed.State;
            return failed.Accepted ? result with { State = finalState } : result;
        }

        // A refusal anywhere means the execution can never finish, whatever else failed first.
        var refused = byItem.FirstOrDefault(entry => entry.Result.Rejection is { IsGovernanceRejection: true });
        if (refused.Result is { Rejection: { } rejection })
        {
            return await FailAsync(refused.Result, $"Work item '{refused.WorkItemName}' was refused at {rejection.DecidingStage} ({rejection.Rule}): {rejection.Message}", revision).ConfigureAwait(false);
        }

        // A version that fails its hash ends the execution with the recorded evidence; its content is never used (ADR-0041).
        var tampered = byItem.FirstOrDefault(entry => entry.Result.IntegrityFailed);
        if (tampered.Result is not null)
        {
            return await FailAsync(tampered.Result, StandardLoop.Shorten(tampered.Result.Failure ?? $"Work item '{tampered.WorkItemName}' read a version that fails its content hash."), revision).ConfigureAwait(false);
        }

        var gaveUp = byItem.FirstOrDefault(entry => entry.Result.ModelCallGaveUp || entry.Result.Infeasible);
        if (gaveUp.Result is not null)
        {
            return await FailAsync(gaveUp.Result, StandardLoop.Shorten(gaveUp.Result.Failure ?? $"The model call for '{gaveUp.WorkItemName}' gave up."), revision).ConfigureAwait(false);
        }

        var firstFailure = byItem.FirstOrDefault(entry => !entry.Result.Completed);
        if (firstFailure.Result is not null)
        {
            return firstFailure.Result;
        }

        var last = results[^1];
        if (current is { Outcome: { Contract: not null } declared, OutcomeArtifact: not null })
        {
            var judged = await CheckOutcomeAsync(tenant, issuer, executionId, correlationId, outcome, start, current, selection, dispatcher, cancellationToken).ConfigureAwait(false);
            current = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) ?? current;
            revision = current.Revision;
            if (current.Phase == ExecutionPhase.Cancelled)
            {
                return new LocalRunResult(false, start, null, null, "Execution was cancelled.", current);
            }

            if (judged.Rejection is { IsGovernanceRejection: true } held)
            {
                var reason = StandardLoop.Shorten($"The outcome '{declared.Name}' was not judged: its evaluation was refused at {held.DecidingStage} ({held.Rule}): {held.Message}");
                return await FailAsync(judged with { Failure = reason }, reason, revision).ConfigureAwait(false);
            }

            if (judged.IntegrityFailed || judged.ModelCallGaveUp || current.CurrentOutcomeVerdict is { Outcome: not QualityOutcomes.Passed })
            {
                return await FailAsync(judged with { Inference = last.Inference }, judged.Failure!, revision).ConfigureAwait(false);
            }

            if (!judged.Completed)
            {
                return judged;
            }
        }

        var completed = await _sender.SendAsync(ExecutionCommand(
            tenant, issuer, executionId, correlationId, "complete", CommandTypes.CompleteExecution, revision,
            new CompleteExecutionPayload()), cancellationToken).ConfigureAwait(false);

        if (!completed.Accepted)
        {
            // All the work has finished, so nothing will publish an outcome that is missing now.
            var unfinished = last with { Completed = false, Failure = completed.Message, State = completed.State, Rejection = completed };
            return completed.Rule == "outcome-missing"
                ? await FailAsync(unfinished, completed.Message, completed.State?.Revision ?? revision).ConfigureAwait(false)
                : unfinished;
        }

        var completedState = completed.State is not null && dispatcher is not null
            ? (await dispatcher.DispatchAsync(tenant, executionId, correlationId, completed.State, cancellationToken).ConfigureAwait(false)).State
            : completed.State;
        return last with { State = completedState };
    }

    /// <summary>
    /// Judges the published outcome by the contract recorded when the execution started (ADR-0063, points 5 and 6). A host whose
    /// application does not have that contract judges nothing: the execution stays open for one that has it. The number of repairs the
    /// application allows now does not matter, because the recorded number counts.
    /// </summary>
    private async Task<LocalRunResult> CheckOutcomeAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, OutcomeCheck? outcome, AdmissionResult start,
        ExecutionState state, ModelSelection? selection, ReactionDispatcher? dispatcher, CancellationToken cancellationToken)
    {
        if (outcome?.Contract is not { } contract || outcome.Declaration with { MaxRepairs = state.Outcome!.MaxRepairs } != state.Outcome)
        {
            return new LocalRunResult(false, start, null, null,
                $"The execution must reach the outcome '{state.Outcome!.Name}' of '{state.Outcome.WorkItemName}' by contract '{state.Outcome.Contract}', and the application run here declares another one, so the outcome was not judged.",
                state);
        }

        try
        {
            ArtifactHash.Verify(state.OutcomeArtifact!);
        }
        catch (ArtifactIntegrityException integrity)
        {
            return await RecordIntegrityFailureAsync(tenant, issuer, executionId, correlationId, state, integrity, cancellationToken).ConfigureAwait(false);
        }

        var judged = await _loop.JudgeOutcomeAsync(
            tenant, executionId, correlationId, outcome with { Contract = WithJudges(contract, selection) }, start, state, cancellationToken).ConfigureAwait(false);
        return await ReactAsync(tenant, issuer, executionId, correlationId, judged, dispatcher, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<CompiledReaction> EffectiveReactions(
        IReadOnlyList<CompiledReaction>? reactions, IReadOnlyList<ProfileSwitch>? thresholdSwitches)
    {
        if (reactions is not null)
        {
            return reactions;
        }

        if (thresholdSwitches is { Count: > 0 })
        {
            return
            [
                new CompiledReaction(
                    "threshold-switches",
                    EventTypes.BudgetThresholdReached,
                    ReactionGuard.Always,
                    thresholdSwitches.Select((sw, index) => new ReactionStatement(index + 1, new SwitchProfileAction(sw.Agent, sw.Profile))).ToArray()),
            ];
        }

        return [];
    }

    private static CommandEnvelope ExecutionCommand(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId,
        string action, string type, long revision, CommandPayload payload) => new(
        new CommandId(action + "-execution-" + executionId.Value),
        action + ":execution:" + executionId.Value,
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

    private async Task<LocalRunResult> RunWhenReadyAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        PlannedWork item,
        IReadOnlyList<(string Name, Task<LocalRunResult> Run)> dependencies,
        AdmissionResult start,
        ExecutionState started,
        ExecutionStart? opening,
        ReactionDispatcher? dispatcher,
        ModelSelection? selection,
        RunningWork running,
        CancellationToken cancellationToken,
        string? spaceName = null)
    {
        var latest = started;
        var published = new Dictionary<string, PublishedArtifact>(StringComparer.Ordinal);
        foreach (var (name, run) in dependencies)
        {
            var result = await run.ConfigureAwait(false);
            if (!result.Completed || result.Inference is null)
            {
                return result;
            }

            published[name] = result.State?.LatestArtifact(name) ?? throw new InvalidOperationException($"'{name}' completed without a published artifact.");
            if (result.State is not null && result.State.Revision > latest.Revision)
            {
                latest = result.State;
            }
        }

        var refreshed = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
        if (refreshed is not null && refreshed.Revision > latest.Revision)
        {
            latest = refreshed;
        }

        if (latest.Phase == ExecutionPhase.Cancelled)
        {
            return new LocalRunResult(false, start, null, null, "Execution was cancelled.", latest);
        }

        // The input is read before any allocation or call. A version whose content fails its hash is recorded and the item stops here (ADR-0041).
        WorkInput workInput;
        try
        {
            // A step that already began reads the versions it pinned (ADR-0041 decision 4); a new step reads the latest.
            workInput = await WorkInputs.ForAsync(_pipeline, latest, item, published, cancellationToken).ConfigureAwait(false);
        }
        catch (ArtifactIntegrityException integrity)
        {
            return await RecordIntegrityFailureAsync(tenant, issuer, executionId, correlationId, latest, integrity, cancellationToken).ConfigureAwait(false);
        }
        catch (UnreadableFieldException unreadable)
        {
            // A published result never changes, so no later run could read the field either.
            return new LocalRunResult(false, start, null, null, StandardLoop.Shorten(unreadable.Message), latest, Infeasible: true);
        }

        // A journaled call keeps the offering it was sent to; a profile changes only work not started yet (ADR-0029).
        var offering = latest.ModelCallOf(item.WorkItemName)?.OfferingId
            ?? (latest.ProfileOf(item.Assignee) is { } profile && item.ProfileOfferings?.GetValueOrDefault(profile) is { } mapped
                ? mapped
                : item.PinnedOfferingId);
        if (selection is not null && latest.ModelCallOf(item.WorkItemName) is null)
        {
            var (chosen, refused) = await AllocateAsync(tenant, issuer, executionId, correlationId, item, latest, selection, opening, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            offering = chosen!;
        }

        var offeredTools = _tools is null
            ? Array.Empty<string>()
            : (item.AgentUses ?? []).Where(name => _tools.Routes.ContainsKey(name)).ToArray();
        var workStep = new WorkStep(
            item.ApplicationName,
            item.WorkItemName,
            item.Assignee,
            item.Instruction,
            workInput.Text,
            item.ArtifactType,
            offering,
            item.ReserveUsd,
            offeredTools.Length > 0 ? offeredTools : null,
            WithJudges(item.Gate, selection),
            workInput.Sources,
            spaceName,
            item.MaySplit,
            item.FallbackChains?.GetValueOrDefault(offering),
            item.OutputLimits,
            item.MayAsk,
            _sandbox is null ? null : item.Commands,
            workInput.WithApplicationInput,
            item.Result,
            item.AgentLimitUsd,
            item.MoneyLimitUsd,
            running);
        var ran = await RunWithSplitsAsync(tenant, issuer, executionId, correlationId, workStep, workInput.Text, opening, cancellationToken).ConfigureAwait(false);
        return await ReactAsync(tenant, issuer, executionId, correlationId, ran, dispatcher, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A gate's judges (ADR-0044 decision 5): the run's selection catalog, which knows the producer's offering, plus any offering
    /// the quality setup adds; the setup's offerings alone when the run pins its offering.
    /// </summary>
    private static GateDefinition? WithJudges(GateDefinition? gate, ModelSelection? selection)
    {
        if (gate is null || selection is null)
        {
            return gate;
        }

        var added = (gate.Judges?.Offerings ?? []).Where(offering => selection.Catalog.Offerings.All(known => known.Id != offering.Id));
        return gate with { Judges = new AgentOS.Resources.OfferingCatalog(selection.Catalog.Version, [.. selection.Catalog.Offerings, .. added]) };
    }

    /// <summary>The most times one step may split and join before the run stops it (ADR-0043). The model's tool rounds bound it too.</summary>
    public const int MaxSplitRounds = 5;

    /// <summary>The artifact type a split item publishes: text for its parent to join, not the parent's own artifact (ADR-0043).</summary>
    public const string SplitArtifactType = "Text";

    /// <summary>
    /// Runs one step. A step that split comes back waiting: its items run first, in dependency order, and then the step runs again to
    /// join their outputs (ADR-0043 decisions 6 and 7). A split item may split in turn, within the depth its agent allows.
    /// <paramref name="read"/> is the text of the step's inputs without a split item's own part of the plan; the items it splits off read it.
    /// </summary>
    private async Task<LocalRunResult> RunWithSplitsAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep step, string read, ExecutionStart? opening, CancellationToken cancellationToken)
    {
        for (var round = 0; ; round++)
        {
            var ran = await _loop.RunAsync(tenant, issuer, executionId, correlationId, step, opening, cancellationToken).ConfigureAwait(false);
            if (!ran.SplitPending || ran.State is null)
            {
                return ran;
            }

            if (round >= MaxSplitRounds)
            {
                return ran with { SplitPending = false, Failure = $"'{step.WorkItemName}' split more than {MaxSplitRounds} times, so the run stopped it." };
            }

            var stopped = await RunSplitItemsAsync(tenant, issuer, executionId, correlationId, step, read, ran.State, opening, cancellationToken).ConfigureAwait(false);
            if (stopped is not null)
            {
                return stopped;
            }
        }
    }

    /// <summary>Runs a step's split items in dependency order. Returns the first one that did not complete, or null when all did.</summary>
    private async Task<LocalRunResult?> RunSplitItemsAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep parent, string parentRead, ExecutionState state,
        ExecutionStart? opening, CancellationToken cancellationToken)
    {
        var splits = state.SplitItemsOf(parent.WorkItemName);
        var order = AdmissionPipeline.SplitOrder(splits.Select(item => (item.WorkItemName, item.After)).ToArray())
            ?? throw new InvalidOperationException($"The split items of '{parent.WorkItemName}' wait for each other in a cycle.");
        foreach (var name in order)
        {
            WorkStep child;
            string read;
            try
            {
                (child, read) = SplitStep(parent, parentRead, splits.Single(item => item.WorkItemName == name), state);
            }
            catch (ArtifactIntegrityException integrity)
            {
                return await RecordIntegrityFailureAsync(tenant, issuer, executionId, correlationId, state, integrity, cancellationToken).ConfigureAwait(false);
            }

            var ran = await RunWithSplitsAsync(tenant, issuer, executionId, correlationId, child, read, opening, cancellationToken).ConfigureAwait(false);
            if (!ran.Completed)
            {
                return ran;
            }

            state = ran.State ?? state;
        }

        return null;
    }

    /// <summary>
    /// The step for one split item (ADR-0043 decisions 6 and 8). It reads its siblings' outputs when it waits for any, and otherwise the
    /// parent's pinned inputs, as the parent was given them; once begun, it reads what it pinned. It runs under the proposer with the
    /// parent's offering and reserve. Its part of the plan is the agent's own text, so it goes with the input, never into the instruction.
    /// Returned with the step is the text of its inputs without that part.
    /// </summary>
    private static (WorkStep Step, string Read) SplitStep(WorkStep parent, string parentRead, SplitWorkItem split, ExecutionState state)
    {
        IReadOnlyList<ArtifactReference> sources = state.Steps.FirstOrDefault(journal => journal.WorkItemName == split.WorkItemName)?.Inputs
            ?? (split.After.Count > 0
                ? split.After
                    .Select(name => state.LatestArtifact(name) ?? throw new InvalidOperationException($"'{name}' completed without a published artifact."))
                    .Select(artifact => new ArtifactReference(artifact.WorkItemName, artifact.Version, artifact.ContentHash))
                    .ToArray()
                : parent.Inputs ?? []);
        var versions = PinnedVersions(state, sources);
        var contents = sources.Select(reference =>
        {
            var artifact = versions[reference.WorkItemName];
            ArtifactHash.Verify(artifact);
            return artifact.Content;
        }).ToArray();
        var text = sources.Count == 0 ? parent.InputText : split.After.Count == 0 ? parentRead : string.Join("\n\n", contents);
        return (new WorkStep(
            parent.ApplicationName,
            split.WorkItemName,
            split.Agent,
            parent.Instruction,
            text + "\n\nYour part of this work item, from your own plan:\n" + split.Instruction,
            SplitArtifactType,
            parent.PinnedOfferingId,
            parent.ReserveUsd,
            parent.Tools,
            Gate: null,
            Inputs: sources,
            Space: null,
            MaySplit: parent.MaySplit,
            MayAsk: parent.MayAsk,
            OutputLimits: parent.OutputLimits,
            Commands: parent.Commands,
            WithApplicationInput: split.After.Count == 0 && parent.WithApplicationInput,
            AgentLimitUsd: parent.AgentLimitUsd,
            MoneyLimitUsd: parent.MoneyLimitUsd,
            Running: parent.Running), text);
    }

    /// <summary>The versions a step pinned when it began, by work item name (ADR-0041 decision 4).</summary>
    internal static Dictionary<string, PublishedArtifact> PinnedVersions(ExecutionState state, IReadOnlyList<ArtifactReference> pinned)
    {
        var versions = new Dictionary<string, PublishedArtifact>(StringComparer.Ordinal);
        foreach (var reference in pinned)
        {
            versions[reference.WorkItemName] = state.Artifacts.FirstOrDefault(artifact =>
                artifact.WorkItemName == reference.WorkItemName && artifact.Version == reference.Version)
                ?? throw new InvalidOperationException($"'{reference.WorkItemName}' version {reference.Version} is pinned by a step but is not published.");
        }

        return versions;
    }

    /// <summary>Records a stored version that fails its hash, so the execution can be failed with that evidence (ADR-0041).</summary>
    private async Task<LocalRunResult> RecordIntegrityFailureAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId,
        ExecutionState state, ArtifactIntegrityException integrity, CancellationToken cancellationToken)
    {
        var recorded = await _sender.SendAsync(ExecutionCommand(
            tenant, issuer, executionId, correlationId, "integrity-" + integrity.WorkItemName + "-" + integrity.Version,
            CommandTypes.RecordArtifactIntegrityFailure, state.Revision,
            new RecordArtifactIntegrityFailurePayload(integrity.WorkItemName, integrity.Version, integrity.ExpectedHash, integrity.ObservedHash)),
            cancellationToken).ConfigureAwait(false);
        // Only a recorded failure ends the execution. A refused record is reported as it is, with nothing recorded to end it on.
        return recorded.Accepted
            ? new LocalRunResult(false, recorded, null, null, StandardLoop.Shorten(integrity.Message), recorded.State, IntegrityFailed: true)
            : new LocalRunResult(false, recorded, null, null, StandardLoop.Shorten(recorded.Message), recorded.State);
    }

    /// <summary>
    /// The offering for a work item whose call has not been journaled: the one already allocated under the
    /// agent's current profile, or a new choice. When nothing is feasible that is recorded and reported.
    /// </summary>
    private async Task<(string? Offering, LocalRunResult? Refused)> AllocateAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId,
        PlannedWork item, ExecutionState state, ModelSelection selection, ExecutionStart? opening, CancellationToken cancellationToken)
    {
        var profile = state.ProfileOf(item.Assignee);
        if (state.AllocationOf(item.WorkItemName) is { } earlier && earlier.Profile == profile)
        {
            return (earlier.OfferingId, null);
        }

        var choice = selection.Needs.Choose(selection.Catalog, item.WorkItemName, item.Assignee, profile);
        var command = ExecutionCommand(
            tenant, issuer, executionId, correlationId, "allocate-" + item.WorkItemName + "-" + (profile ?? "default"), CommandTypes.Allocate,
            state.Revision, new AllocatePayload(item.WorkItemName, item.Assignee, profile, choice.ChosenId, ModelNeeds.Describe(choice, selection.Needs.RequirementsOf(item.Assignee, profile))));
        var sent = await _sender.SendAsync(command, cancellationToken).ConfigureAwait(false);
        var start = sent;
        if (!sent.Accepted || sent.State is null)
        {
            return (null, new LocalRunResult(false, start, null, null, sent.Message, sent.State, sent));
        }

        if (choice.ChosenId is null)
        {
            var reasons = string.Join("; ", choice.Excluded.Select(excluded => excluded.OfferingId + " " + excluded.Reason));
            return (null, new LocalRunResult(
                false, start, null, null,
                StandardLoop.Shorten($"No offering is feasible for work item '{item.WorkItemName}': {reasons}"),
                sent.State, Infeasible: true));
        }

        return (sent.State.AllocationOf(item.WorkItemName)?.OfferingId ?? choice.ChosenId, null);
    }

    /// <summary>
    /// Records a newly crossed budget threshold, then dispatches any new events from the execution's
    /// ordered event log through <paramref name="dispatcher"/> (ADR-0047). Each reaction command's
    /// idempotency key is derived from the reaction id, statement position, and triggering event id,
    /// so a resumed run finishes a reaction that was cut short and never repeats one.
    /// </summary>
    private async Task<LocalRunResult> ReactAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId,
        LocalRunResult ran, ReactionDispatcher? dispatcher, CancellationToken cancellationToken)
    {
        var state = ran.State;
        if (dispatcher is null || state is null)
        {
            return ran;
        }

        if (state.Phase == ExecutionPhase.Running && !state.BudgetThresholdReached && _pipeline.ThresholdCrossed(state))
        {
            var recorded = await _sender.SendAsync(ExecutionCommand(
                tenant, issuer, executionId, correlationId, "threshold", CommandTypes.RecordBudgetThreshold, state.Revision,
                new RecordBudgetThresholdPayload()), cancellationToken).ConfigureAwait(false);
            state = recorded.State ?? state;
        }

        var dispatched = await dispatcher.DispatchAsync(tenant, executionId, correlationId, state, cancellationToken).ConfigureAwait(false);
        return ran with { State = dispatched.State };
    }
}

/// <summary>One planned work item. A plan lists dependencies before the items that need them.</summary>
/// <param name="FallbackChains">
/// Fallback offering ids by starting offering id, from the offerings catalog (ADR-0048).
/// </param>
/// <param name="Parameters">The capability's parameter names, in the order of <paramref name="ArgumentSources"/>; they label the item's inputs when it has several.</param>
/// <param name="TextInputs">The application inputs that stand for the execution's input text.</param>
/// <param name="Result">How the item's answer is checked against its declared type (ADR-0065), or null for plain text.</param>
/// <param name="InputTypes">The declared types of the results its arguments can read a field of, by work item name.</param>
/// <param name="AgentLimitUsd">The assignee's spend limit on the item, which bounds what its calls reserve (ADR-0067). Null when there is none, or when <paramref name="ReserveUsd"/> was given explicitly. Judges are not affected.</param>
/// <param name="MoneyLimitUsd">The application's money limit, which bounds what every call reserves, judges included (ADR-0069). Null when there is none, or when <paramref name="ReserveUsd"/> was given explicitly.</param>
public sealed record PlannedWork(
    string ApplicationName,
    string WorkItemName,
    string Assignee,
    string Instruction,
    string ArtifactType,
    string PinnedOfferingId,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> ArgumentSources,
    decimal? ReserveUsd = null,
    IReadOnlyDictionary<string, string>? ProfileOfferings = null,
    IReadOnlyList<string>? AgentUses = null,
    GateDefinition? Gate = null,
    bool MaySplit = false,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? FallbackChains = null,
    IReadOnlyDictionary<string, long>? OutputLimits = null,
    bool MayAsk = false,
    IReadOnlyList<RunnableCommand>? Commands = null,
    IReadOnlyList<string>? Parameters = null,
    IReadOnlyList<string>? TextInputs = null,
    DeclaredAnswer? Result = null,
    IReadOnlyDictionary<string, IDeclaredResult>? InputTypes = null,
    decimal? AgentLimitUsd = null,
    decimal? MoneyLimitUsd = null);

/// <summary>Choose each work item's offering from <paramref name="Catalog"/> instead of pinning one.</summary>
public sealed record ModelSelection(AgentOS.Resources.OfferingCatalog Catalog, ModelNeeds Needs);

/// <summary>A reaction's <c>switch Agent to profile Name</c>.</summary>
public sealed record ProfileSwitch(string Agent, string Profile);

/// <summary>The text a work item reads, and the artifact versions that text came from (ADR-0041).</summary>
/// <param name="Parts">Each input by its label, in the order the arguments name them, when there are several.</param>
/// <param name="WithApplicationInput">True when the application's input is one of several inputs.</param>
public sealed record WorkInput(
    string Text, IReadOnlyList<ArtifactReference> Sources, IReadOnlyList<(string Name, string Text)>? Parts = null, bool WithApplicationInput = false);

/// <summary>
/// The input of a work item: every artifact its arguments name, and the application's input when an argument names it, each once,
/// in the order written. An argument can name one field of a checked result, such as <c>read.output.total</c> (ADR-0065). One input is sent as it is. Several are quoted as data, each under the capability's parameter it was
/// passed for, as the quality engine quotes a judge's inputs. An item whose arguments name neither receives the application's input.
/// </summary>
public static class WorkInputs
{
    /// <summary>
    /// The input of <paramref name="item"/>. A step that began reads what it began with (ADR-0041 decision 4): the versions it pinned,
    /// and the application's input only if its start says so. A new step reads <paramref name="published"/>.
    /// </summary>
    public static async Task<WorkInput> ForAsync(
        AdmissionPipeline pipeline, ExecutionState state, PlannedWork item, IReadOnlyDictionary<string, PublishedArtifact> published, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(item);
        var pinned = state.Steps.FirstOrDefault(step => step.WorkItemName == item.WorkItemName)?.Inputs;
        var textInputs = item.TextInputs ?? [];
        if (pinned is { Count: > 0 } && item.ArgumentSources.SelectMany(NamesIn).Any(textInputs.Contains)
            && !await BeganWithApplicationInputAsync(pipeline, state.Id, item.WorkItemName, cancellationToken).ConfigureAwait(false))
        {
            textInputs = [];
        }

        return Resolve(
            item.ArgumentSources, item.DependsOn, state.Input, pinned is null ? published : LocalWorkRunner.PinnedVersions(state, pinned), item.Parameters, textInputs,
            item.InputTypes, began: pinned is not null);
    }

    /// <param name="artifacts">The versions to read. A named artifact that is not among them is left out: a step reads only what it pinned.</param>
    /// <param name="parameters">The capability's parameter names, in the order of the arguments.</param>
    /// <param name="textInputs">The application inputs that stand for <paramref name="applicationInput"/>.</param>
    /// <param name="types">The declared types of the artifacts, by work item name: an argument can name one field of such a result.</param>
    /// <param name="began">True for a step that has begun. One that began before fields were read was given the whole result, and still is.</param>
    /// <exception cref="UnreadableFieldException">An argument names a field of a result that was not checked against its declared type.</exception>
    public static WorkInput Resolve(
        IReadOnlyList<string> argumentSources,
        IReadOnlyList<string> dependsOn,
        string applicationInput,
        IReadOnlyDictionary<string, PublishedArtifact> artifacts,
        IReadOnlyList<string>? parameters = null,
        IReadOnlyList<string>? textInputs = null,
        IReadOnlyDictionary<string, IDeclaredResult>? types = null,
        bool began = false)
    {
        var inputs = new List<(PublishedArtifact? Artifact, string Field, string Text, List<string> Labels)>();
        for (var index = 0; index < argumentSources.Count; index++)
        {
            var field = FieldOf(argumentSources[index]);
            var named = NamesIn(argumentSources[index])
                .Where(name => dependsOn.Contains(name) ? artifacts.ContainsKey(name) : textInputs?.Contains(name) == true)
                .Distinct().ToArray();
            foreach (var name in named)
            {
                var artifact = dependsOn.Contains(name) ? artifacts[name] : null;
                var parameter = index < parameters?.Count ? parameters[index] : null;
                // A field is read from the whole version, which is what the step pins, so two fields of one result are two inputs.
                var (text, read) = artifact is null
                    ? (applicationInput, "")
                    : Read(artifact, argumentSources[index], field is { } inside && inside.Work == name ? inside.Path : [], types?.GetValueOrDefault(name), began);
                var label = parameter is null ? name + read : named.Length == 1 ? parameter : parameter + ": " + name;
                if (inputs.Find(input => input.Artifact == artifact && input.Field == read).Labels is { } labels)
                {
                    labels.Add(label);
                    continue;
                }

                inputs.Add((artifact, read, text, [label]));
            }
        }

        var sources = inputs.Select(input => input.Artifact).OfType<PublishedArtifact>().Distinct()
            .Select(artifact => new ArtifactReference(artifact.WorkItemName, artifact.Version, artifact.ContentHash)).ToArray();
        if (inputs.Count < 2)
        {
            return new WorkInput(inputs is [var only] ? only.Text : applicationInput, sources);
        }

        var parts = inputs.Select(input => (string.Join(", ", input.Labels), input.Text)).ToArray();
        return new WorkInput(StandardLoop.SeveralInputs(parts), sources, parts, inputs.Any(input => input.Artifact is null));
    }

    /// <summary>The text of a result, or of the one field of it that <paramref name="path"/> names, and that field's name after a dot.</summary>
    private static (string Text, string Field) Read(PublishedArtifact artifact, string source, IReadOnlyList<string> path, IDeclaredResult? type, bool began)
    {
        ArtifactHash.Verify(artifact);
        // A package built before the compiler checked fields can name one its type does not have. It is given the whole result, as it was.
        if (path.Count == 0 || type is not DeclaredResult declared || !declared.HasField(path))
        {
            return (artifact.Content, "");
        }

        if (artifact.Format != ArtifactFormats.Json)
        {
            return began
                ? (artifact.Content, "")
                : throw new UnreadableFieldException(
                    $"The argument '{source}' names a field, and the result of '{artifact.WorkItemName}' was published before results were checked against their type, so no field of it can be read. Start a new execution.");
        }

        return type.TryField(artifact.Content, path, readable: false, out var value)
            ? (value ?? "null", "." + string.Join('.', path))
            : throw new UnreadableFieldException(
                $"The argument '{source}' names a field, and the result of '{artifact.WorkItemName}' was published for another version of the type {type.Name}. Start a new execution.");
    }

    /// <summary>The work item and the field that an argument such as <c>read.output.supplier.name</c> names, or null for anything else.</summary>
    internal static (string Work, IReadOnlyList<string> Path)? FieldOf(string source)
    {
        var diagnostics = new DiagnosticBag();
        var expression = Parser.ParseStandaloneExpression(source, diagnostics);
        return !diagnostics.HasErrors && ContractReferences.WorkField(expression) is { Path.Count: > 0 } field ? field : null;
    }

    /// <summary>
    /// The names <paramref name="source"/> refers to, in the order written: whole identifiers, not part of a longer name,
    /// a member after '.', or text inside a string literal.
    /// </summary>
    internal static IEnumerable<string> NamesIn(string source)
    {
        var tokens = new Lexer(source, new DiagnosticBag()).Tokenize();
        return tokens.Where((token, index) => token.Kind == SyntaxKind.Identifier && (index == 0 || tokens[index - 1].Kind != SyntaxKind.Dot))
            .Select(token => token.Text);
    }

    /// <summary>What the step's start recorded. A step that began before starts recorded it was given its pinned versions alone.</summary>
    private static async Task<bool> BeganWithApplicationInputAsync(
        AdmissionPipeline pipeline, ExecutionId executionId, string workItemName, CancellationToken cancellationToken)
    {
        foreach (var recorded in await pipeline.ExecutionEventsAsync(executionId, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (recorded.Type == EventTypes.StepStarted)
            {
                using var payload = JsonDocument.Parse(recorded.PayloadJson);
                if (payload.RootElement.GetProperty("workItemName").GetString() == workItemName)
                {
                    return payload.RootElement.TryGetProperty("withApplicationInput", out var with) && with.GetBoolean();
                }
            }
        }

        return false;
    }
}
