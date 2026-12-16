using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Diagnostics;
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

    /// <param name="maxFailedAttempts">Failed attempts a model call gets, counted across runs, before the execution fails.</param>
    public LocalWorkRunner(AdmissionPipeline pipeline, IInferenceGateway gateway, int maxFailedAttempts = StandardLoop.DefaultMaxFailedAttempts)
    {
        _loop = new StandardLoop(pipeline, gateway, maxFailedAttempts);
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
        _loop.RunAsync(tenant, issuer, executionId, correlationId, step, cancellationToken: cancellationToken);

    /// <summary>
    /// Runs every work item of <paramref name="plan"/> on one execution, then completes the
    /// execution. Each item starts as soon as the items it depends on have published, so items
    /// that do not depend on each other run concurrently. An item whose argument names an
    /// earlier item receives that item's artifact as its input. A completed item is not run
    /// again (ADR-0014). The plan must list every dependency before the items that need it.
    /// The result is the first failure in plan order, or the last item's result once the
    /// execution is completed. When that failure is a governance rejection, or a model call that
    /// has used up its failed attempts, the execution can never finish, so it is failed; any other
    /// failure, such as a model call that did not return this time, leaves it running for a later
    /// run to resume. <paramref name="opening"/> joins an
    /// execution someone else started; by default the run starts it as <paramref name="issuer"/>.
    /// <paramref name="applicationInput"/> is stored when this run starts the execution; a run
    /// that resumes one uses the stored input instead, so an execution never mixes two inputs.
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
        IReadOnlyList<ProfileSwitch>? thresholdSwitches = null)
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
            new StartExecutionPayload(plan[0].ApplicationName, applicationInput)), cancellationToken).ConfigureAwait(false);
        if (!start.Accepted || start.State is null)
        {
            return new LocalRunResult(false, start, null, null, start.Message, start.State, start);
        }

        var runs = new Dictionary<string, Task<LocalRunResult>>(StringComparer.Ordinal);
        foreach (var item in plan)
        {
            var dependencies = item.DependsOn.Where(inPlan.Contains).Select(name => (name, runs[name])).ToList();

            // Task.Run so a root item does not run to completion here before its siblings start.
            runs[item.WorkItemName] = Task.Run(
                () => RunWhenReadyAsync(tenant, issuer, executionId, correlationId, item, dependencies, start.State, opening, thresholdSwitches ?? [], cancellationToken),
                cancellationToken);
        }

        var results = await Task.WhenAll(plan.Select(item => runs[item.WorkItemName])).ConfigureAwait(false);
        var revision = results.Max(result => result.State?.Revision ?? 0);
        var byItem = plan.Select((item, index) => (item.WorkItemName, Result: results[index])).ToArray();

        // A refusal anywhere means the execution can never finish, whatever else failed first.
        var refused = byItem.FirstOrDefault(entry => entry.Result.Rejection is { IsGovernanceRejection: true });
        if (refused.Result is { Rejection: { } rejection })
        {
            var failed = await _sender.SendAsync(ExecutionCommand(
                tenant, issuer, executionId, correlationId, "fail", CommandTypes.FailExecution, revision,
                new FailExecutionPayload($"Work item '{refused.WorkItemName}' was refused at {rejection.DecidingStage} ({rejection.Rule}): {rejection.Message}")),
                cancellationToken).ConfigureAwait(false);
            return failed.Accepted ? refused.Result with { State = failed.State } : refused.Result;
        }

        var gaveUp = byItem.FirstOrDefault(entry => entry.Result.ModelCallGaveUp);
        if (gaveUp.Result is not null)
        {
            var failed = await _sender.SendAsync(ExecutionCommand(
                tenant, issuer, executionId, correlationId, "fail", CommandTypes.FailExecution, revision,
                new FailExecutionPayload(StandardLoop.Shorten(gaveUp.Result.Failure ?? $"The model call for '{gaveUp.WorkItemName}' gave up."))),
                cancellationToken).ConfigureAwait(false);
            return failed.Accepted ? gaveUp.Result with { State = failed.State } : gaveUp.Result;
        }

        var firstFailure = byItem.FirstOrDefault(entry => !entry.Result.Completed);
        if (firstFailure.Result is not null)
        {
            return firstFailure.Result;
        }

        var last = results[^1];
        var completed = await _sender.SendAsync(ExecutionCommand(
            tenant, issuer, executionId, correlationId, "complete", CommandTypes.CompleteExecution, revision,
            new CompleteExecutionPayload()), cancellationToken).ConfigureAwait(false);

        return completed.Accepted
            ? last with { State = completed.State }
            : last with { Completed = false, Failure = completed.Message, State = completed.State, Rejection = completed };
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
        ExecutionState started,
        ExecutionStart? opening,
        IReadOnlyList<ProfileSwitch> thresholdSwitches,
        CancellationToken cancellationToken)
    {
        var latest = started;
        var published = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, run) in dependencies)
        {
            var result = await run.ConfigureAwait(false);
            if (!result.Completed || result.Inference is null)
            {
                return result;
            }

            published[name] = result.Inference.Content;
            if (result.State is not null && result.State.Revision > latest.Revision)
            {
                latest = result.State;
            }
        }

        // A journaled call keeps the offering it was sent to; a profile changes only work not started yet (ADR-0029).
        var offering = latest.ModelCalls.FirstOrDefault(call => call.WorkItemName == item.WorkItemName)?.OfferingId
            ?? (latest.ProfileOf(item.Assignee) is { } profile && item.ProfileOfferings?.GetValueOrDefault(profile) is { } mapped
                ? mapped
                : item.PinnedOfferingId);

        var ran = await _loop.RunAsync(
            tenant,
            issuer,
            executionId,
            correlationId,
            new WorkStep(
                item.ApplicationName,
                item.WorkItemName,
                item.Assignee,
                item.Instruction,
                WorkInputs.For(item.ArgumentSources, item.DependsOn, started.Input, published),
                item.ArtifactType,
                offering,
                item.ReserveUsd),
            opening,
            cancellationToken).ConfigureAwait(false);
        return await ReactAsync(tenant, issuer, executionId, correlationId, item.ApplicationName, ran, thresholdSwitches, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a newly crossed budget threshold, then makes the application's profile switches. Both use a key
    /// fixed per execution, so a resumed run finishes a reaction that was cut short and never repeats one.
    /// A refused switch is recorded by admission and leaves the work as it is.
    /// </summary>
    private async Task<LocalRunResult> ReactAsync(
        TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, string applicationName,
        LocalRunResult ran, IReadOnlyList<ProfileSwitch> switches, CancellationToken cancellationToken)
    {
        var state = ran.State;
        if (switches.Count == 0 || state is null || state.Phase != ExecutionPhase.Running)
        {
            return ran;
        }

        if (!state.BudgetThresholdReached)
        {
            // Sent only once crossed: a refusal would be remembered under the key and block the real one.
            if (!_pipeline.ThresholdCrossed(state))
            {
                return ran;
            }

            var recorded = await _sender.SendAsync(ExecutionCommand(
                tenant, issuer, executionId, correlationId, "threshold", CommandTypes.RecordBudgetThreshold, state.Revision,
                new RecordBudgetThresholdPayload()), cancellationToken).ConfigureAwait(false);
            if (recorded.State is null || !recorded.State.BudgetThresholdReached)
            {
                return ran;
            }

            state = recorded.State;
        }

        var reactor = Deployment.Reactor(applicationName);
        foreach (var change in switches.Where(change => state.ProfileOf(change.Agent) != change.Profile).ToList())
        {
            var sent = await _sender.SendAsync(ExecutionCommand(
                tenant, reactor, executionId, correlationId, "switch-" + change.Agent + "-" + change.Profile, CommandTypes.SwitchAgentProfile,
                state.Revision, new SwitchAgentProfilePayload(change.Agent, change.Profile)), cancellationToken).ConfigureAwait(false);
            state = sent.State ?? state;
        }

        return ran with { State = state };
    }
}

/// <summary>One planned work item. A plan lists dependencies before the items that need them.</summary>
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
    IReadOnlyDictionary<string, string>? ProfileOfferings = null);

/// <summary>A reaction's <c>switch Agent to profile Name</c>.</summary>
public sealed record ProfileSwitch(string Agent, string Profile);

public static class WorkInputs
{
    public static string For(
        IReadOnlyList<string> argumentSources,
        IReadOnlyList<string> dependsOn,
        string applicationInput,
        IReadOnlyDictionary<string, string> artifacts)
    {
        foreach (var source in argumentSources)
        {
            foreach (var name in dependsOn)
            {
                if (Mentions(source, name) && artifacts.TryGetValue(name, out var content))
                {
                    return content;
                }
            }
        }

        return applicationInput;
    }

    /// <summary>
    /// True when <paramref name="source"/> refers to <paramref name="name"/> as a whole identifier,
    /// not as part of a longer name, a member after '.', or text inside a string literal.
    /// </summary>
    private static bool Mentions(string source, string name)
    {
        var tokens = new Lexer(source, new DiagnosticBag()).Tokenize();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == SyntaxKind.Identifier
                && tokens[i].Text == name
                && (i == 0 || tokens[i - 1].Kind != SyntaxKind.Dot))
            {
                return true;
            }
        }

        return false;
    }
}
