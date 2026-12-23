using System.Text;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Gateways.Agents;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Sends each admitted external delegation to its agent and follows the agent's task until it ends (ADR-0055, points 4 and 5).
/// Everything it knows is in the execution store, so a host that restarts carries on where the last one stopped:
/// <list type="bullet">
/// <item>Requested: it sets the time-limit timer, records Sending, then sends the message under an id fixed for the delegation.</item>
/// <item>Sending, found after a restart: whether the agent got the message is unknown. It sends again, under the same id, only
/// when the agents file says the agent recognises a resent message; otherwise it holds the delegation for a person, keeping
/// its reservation, and never starts a second task.</item>
/// <item>Running: it asks for the task's state each time a durable poll timer fires, until the task ends or the time limit
/// passes, when it cancels the task.</item>
/// <item>Completed: it checks the returned artifact type and size limit, runs the work item's quality gate on the draft as
/// untrusted data, publishes a passing draft with external provenance (held for a person's check while no sandbox or
/// calibration record covers the external agent), and settles the reservation at the declared price.</item>
/// </list>
/// Every move is an admitted command under a key fixed for that move, so hosts that run it at once, or one that runs it again,
/// change nothing twice. The agent's key is read from its environment variable when it is needed and never recorded.
/// </summary>
public sealed class ExternalDelegationFollower(
    AdmissionPipeline pipeline,
    IExternalDelegationStore delegations,
    IAgentGateway gateway,
    ExternalAgentDirectory agents,
    IReadOnlyList<PlannedWork> plan,
    TenantId tenant,
    string applicationName,
    Principal issuer,
    Func<string, string?>? readVariable = null,
    IInferenceGateway? inferenceGateway = null,
    int maxArtifactBytes = AdmissionPipeline.MaxPayloadChars)
{
    public const int BatchSize = 50;

    private readonly CommandSender _sender = new(pipeline);
    private readonly Func<string, string?> _readVariable = readVariable ?? Environment.GetEnvironmentVariable;

    /// <summary>The offering id recorded on a draft produced by an external agent (ADR-0055, AC-1).</summary>
    public static string ExternalOfferingId(string agentName) => $"external:{agentName}";

    /// <summary>The message id sent for a delegation: the same every time it is sent, so an agent that recognises it starts one task.</summary>
    public static string MessageId(ExecutionId executionId, int ordinal) => $"{executionId.Value}:external:{ordinal}";

    public static string LimitTimer(int ordinal) => $"a2a-limit:{ordinal}";

    public static string PollTimer(int ordinal, int poll) => $"a2a-poll:{ordinal}:{poll}";

    /// <summary>Moves every open delegation of the application on by one step where it can, and returns how many moved.</summary>
    public async Task<int> AdvanceAsync(CancellationToken cancellationToken = default)
    {
        var moved = 0;
        foreach (var executionId in await delegations.ExecutionsWithExternalWorkAsync(tenant, applicationName, BatchSize, cancellationToken).ConfigureAwait(false))
        {
            var state = await pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                continue;
            }

            // Like timers, the follower has no correlation of its own: it works for the request that started the execution.
            var correlation = (await pipeline.ExecutionEventsAsync(executionId, cancellationToken: cancellationToken).ConfigureAwait(false))[0].CorrelationId;
            for (var index = 0; index < (state.ExternalDelegations?.Count ?? 0); index++)
            {
                var delegation = state.ExternalDelegations![index];
                if (delegation.Status is ExternalDelegationStatus.Requested or ExternalDelegationStatus.Sending or ExternalDelegationStatus.Running)
                {
                    var step = new Step(state, correlation, index + 1, delegation);
                    var after = await AdvanceOneAsync(step, cancellationToken).ConfigureAwait(false);
                    if (after is not null)
                    {
                        moved++;
                        state = after;
                    }
                }
            }
        }

        return moved;
    }

    private sealed record Step(ExecutionState State, CorrelationId Correlation, int Ordinal, ExternalDelegation Delegation);

    private async Task<ExecutionState?> AdvanceOneAsync(Step step, CancellationToken cancellationToken)
    {
        var agent = agents.Find(step.Delegation.Agent);
        if (agent is null)
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed,
                reason: $"The agents file no longer names the agent '{step.Delegation.Agent}'.", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        switch (step.Delegation.Status)
        {
            case ExternalDelegationStatus.Requested:
                var limit = new DurableTimer(LimitTimer(step.Ordinal), TimerPurposes.Wake, pipeline.Clock.GetUtcNow().AddMinutes(agent.Settings.TimeLimitMinutes));
                var timed = await SetTimerAsync(step, limit, cancellationToken).ConfigureAwait(false);
                var sending = await RecordAsync(step with { State = timed }, "sending", ExternalDelegationStatus.Sending, cancellationToken: cancellationToken).ConfigureAwait(false);
                return sending is null ? null : await SendAsync(step with { State = sending }, agent, cancellationToken).ConfigureAwait(false);

            case ExternalDelegationStatus.Sending when agent.Settings.RecognisesDuplicates:
                return await SendAsync(step, agent, cancellationToken).ConfigureAwait(false);

            case ExternalDelegationStatus.Sending:
                return await RecordAsync(step, "end", ExternalDelegationStatus.Held,
                    reason: $"AgentOS cannot tell whether '{agent.Settings.Name}' received this work: the host stopped while sending it, and the agents file "
                        + "does not say that the agent recognises a resent message. It is not sent again; a person decides, and its reservation is kept.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

            default:
                return await FollowAsync(step, agent, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ExecutionState?> SendAsync(Step step, ExternalAgentDirectory.ExternalAgent agent, CancellationToken cancellationToken)
    {
        var work = plan.FirstOrDefault(item => item.WorkItemName == step.Delegation.WorkItemName);
        if (work is null)
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed,
                reason: $"The work item '{step.Delegation.WorkItemName}' is not in the deployment's plan, so there is nothing to send.", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        WorkInput input;
        try
        {
            var latest = step.State.Artifacts
                .GroupBy(artifact => artifact.WorkItemName, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.MaxBy(artifact => artifact.Version)!, StringComparer.Ordinal);
            input = WorkInputs.Resolve(work.ArgumentSources, work.DependsOn, step.State.Input, latest);
        }
        catch (ArtifactIntegrityException integrity)
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed, reason: integrity.Message, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var key = KeyOf(agent);
        AgentSendResult result;
        try
        {
            result = await gateway.SendMessageAsync(
                agent.Card, new AgentMessage(MessageId(step.State.Id, step.Ordinal), work.Instruction, [new DeclaredInput("input", input.Text)]), key, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AgentGatewayException failure) when (failure.Definite)
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed, reason: Redact(failure.Message, key), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (AgentGatewayException failure)
        {
            if (agent.Settings.RecognisesDuplicates)
            {
                // It stays Sending; the next round sends the same message again, which the agent says it recognises.
                return null;
            }

            return await RecordAsync(step, "end", ExternalDelegationStatus.Held,
                reason: $"No answer came to the message, so AgentOS cannot tell whether '{agent.Settings.Name}' received it: {Redact(failure.Message, key)}. "
                    + "It is not sent again; a person decides, and its reservation is kept.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (result.TaskId is null)
        {
            // A direct reply: validate, check its quality gate, publish with provenance, and settle (ADR-0055, AC-1/6/7/10).
            return await AcceptCompletedResultAsync(step, agent, result, cancellationToken).ConfigureAwait(false);
        }

        var settled = await SettleAsync(step, agent, key, result, "running", cancellationToken).ConfigureAwait(false);

        // The first poll is set as soon as the task is known, so following it does not wait for another round.
        return settled?.ExternalDelegations![step.Ordinal - 1].Status == ExternalDelegationStatus.Running
            ? await SetPollAsync(step with { State = settled }, agent, 0, cancellationToken).ConfigureAwait(false)
            : settled;
    }

    private async Task<ExecutionState?> FollowAsync(Step step, ExternalAgentDirectory.ExternalAgent agent, CancellationToken cancellationToken)
    {
        var key = KeyOf(agent);
        var taskId = step.Delegation.TaskId!;
        if (step.State.TimerNamed(LimitTimer(step.Ordinal)) is { Status: TimerStatus.Fired })
        {
            await TryCancelAsync(agent, taskId, key, cancellationToken).ConfigureAwait(false);
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed,
                reason: $"The task passed its time limit of {agent.Settings.TimeLimitMinutes} minutes and was cancelled.", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var polls = (step.State.Timers ?? []).Count(timer => timer.Name.StartsWith($"a2a-poll:{step.Ordinal}:", StringComparison.Ordinal));
        var last = polls == 0 ? null : step.State.TimerNamed(PollTimer(step.Ordinal, polls - 1));
        if (last is { Status: TimerStatus.Set })
        {
            return null;
        }

        if (last is null)
        {
            return await SetPollAsync(step, agent, 0, cancellationToken).ConfigureAwait(false);
        }

        AgentSendResult result;
        try
        {
            result = await gateway.GetTaskAsync(agent.Card, taskId, key, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentGatewayException failure)
        {
            await TryCancelAsync(agent, taskId, key, cancellationToken).ConfigureAwait(false);
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed,
                reason: $"Following the task failed: {Redact(failure.Message, key)}", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var settled = await SettleAsync(step, agent, key, result with { TaskId = taskId }, $"state-{polls}", cancellationToken).ConfigureAwait(false);
        var after = settled ?? step.State;
        return after.ExternalDelegations![step.Ordinal - 1].Status == ExternalDelegationStatus.Running
            ? await SetPollAsync(step with { State = after }, agent, polls, cancellationToken).ConfigureAwait(false) ?? settled
            : settled;
    }

    /// <summary>Records what the agent said of its task: ended, interrupted (cancelled, since AgentOS never answers), or still going.</summary>
    private async Task<ExecutionState?> SettleAsync(
        Step step, ExternalAgentDirectory.ExternalAgent agent, string? key, AgentSendResult result, string move, CancellationToken cancellationToken)
    {
        var name = agent.Settings.Name;
        if (A2ATaskStates.IsInterrupted(result.State))
        {
            await TryCancelAsync(agent, result.TaskId!, key, cancellationToken).ConfigureAwait(false);
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State,
                $"'{name}' asked for {(result.State == A2ATaskStates.InputRequired ? "more input" : "authorization")}, which AgentOS does not give, so its task was cancelled.",
                cancellationToken).ConfigureAwait(false);
        }

        if (result.State == A2ATaskStates.Completed)
        {
            return await AcceptCompletedResultAsync(step, agent, result, cancellationToken).ConfigureAwait(false);
        }

        if (A2ATaskStates.IsTerminal(result.State))
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State,
                $"'{name}' reported its task as {result.State}.", cancellationToken).ConfigureAwait(false);
        }

        if (step.Delegation.Status == ExternalDelegationStatus.Running && step.Delegation.TaskState == result.State)
        {
            return null;
        }

        return await RecordAsync(step, move, ExternalDelegationStatus.Running, result.TaskId, result.State, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task TryCancelAsync(ExternalAgentDirectory.ExternalAgent agent, string taskId, string? key, CancellationToken cancellationToken)
    {
        try
        {
            await gateway.CancelTaskAsync(agent.Card, taskId, key, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentGatewayException)
        {
            // The delegation ends either way; the reason it records says why.
        }
    }

    private Task<ExecutionState?> SetPollAsync(Step step, ExternalAgentDirectory.ExternalAgent agent, int poll, CancellationToken cancellationToken) =>
        SetTimerAsync(step, new DurableTimer(PollTimer(step.Ordinal, poll), TimerPurposes.Wake, pipeline.Clock.GetUtcNow().AddSeconds(agent.Settings.PollSeconds)), cancellationToken)!;

    private async Task<ExecutionState> SetTimerAsync(Step step, DurableTimer timer, CancellationToken cancellationToken)
    {
        if (step.State.TimerNamed(timer.Name) is not null)
        {
            return step.State;
        }

        var result = await _sender.SendAsync(TimerService.Set(tenant, issuer, step.State.Id, step.Correlation, timer, step.State.Revision), cancellationToken).ConfigureAwait(false);
        if (!result.Accepted)
        {
            throw new InvalidOperationException($"The host could not set the timer '{timer.Name}': {result.Rule}: {result.Message}");
        }

        return result.State ?? step.State;
    }

    private async Task<ExecutionState?> RecordAsync(
        Step step, string move, ExternalDelegationStatus status, string? taskId = null, string? taskState = null, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new RecordExternalDelegationPayload(step.Delegation.WorkItemName, status.ToString(), taskId, taskState, Trim(reason));
        var command = new CommandEnvelope(
            new CommandId($"external-{move}-{step.Ordinal}-execution-{step.State.Id.Value}"),
            $"external:{step.State.Id.Value}:{step.Ordinal}:{move}",
            CommandTypes.RecordExternalDelegation,
            TypeVersion: 1,
            new SubjectRef(SubjectKinds.Execution, step.State.Id.Value),
            step.State.Revision,
            issuer,
            tenant,
            step.State.Id,
            step.Correlation,
            null,
            payload);
        var result = await _sender.SendAsync(command, cancellationToken).ConfigureAwait(false);
        if (!result.Accepted || result.Duplicate)
        {
            // Another host moved it first, or the execution ended: this host does nothing more with it, and the next round
            // reads where it is now. A duplicate means another host made this very move, so it is that host's to carry on.
            return null;
        }

        return result.State;
    }

    /// <summary>
    /// Validates a completed external agent's artifacts (type and size limit), runs the work item's quality gate as untrusted data,
    /// publishes a passing draft with external provenance (held for a person's check when uncovered), and settles the reservation
    /// (ADR-0055, AC-1, AC-6, AC-7, AC-10).
    /// </summary>
    private async Task<ExecutionState?> AcceptCompletedResultAsync(
        Step step, ExternalAgentDirectory.ExternalAgent agent, AgentSendResult result, CancellationToken cancellationToken)
    {
        var work = plan.FirstOrDefault(item => item.WorkItemName == step.Delegation.WorkItemName);
        if (work is null)
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State,
                $"The work item '{step.Delegation.WorkItemName}' is not in the deployment's plan, so the external result cannot be checked.",
                cancellationToken).ConfigureAwait(false);
        }

        if (!TryExtractArtifact(result, work, maxArtifactBytes, out var content, out var refusal))
        {
            return await RecordAsync(step, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State, refusal, cancellationToken).ConfigureAwait(false);
        }

        var current = step;
        if (work.Gate is { } gate)
        {
            var loop = new StandardLoop(pipeline, inferenceGateway ?? new UnavailableInferenceGateway());
            var workStep = new WorkStep(
                work.ApplicationName, work.WorkItemName, work.Assignee, work.Instruction, "", work.ArtifactType, work.PinnedOfferingId,
                ReserveUsd: work.ReserveUsd, Gate: gate);
            var (judgedState, verdict, error) = await loop.EvaluateExternalDraftAsync(
                tenant, current.State.Id, current.Correlation, workStep, current.State,
                current.Ordinal, ExternalOfferingId(agent.Settings.Name), content, cancellationToken).ConfigureAwait(false);
            if (error is not null || judgedState is null || verdict is null)
            {
                return await RecordAsync(current, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State,
                    $"Quality gate '{gate.Contract}' could not evaluate the external result: {error ?? "no verdict recorded"}.",
                    cancellationToken).ConfigureAwait(false);
            }

            current = current with { State = judgedState };
            if (!verdict.Passed)
            {
                var failedCriteria = verdict.NotPassed.Count > 0 ? string.Join(", ", verdict.NotPassed) : verdict.Outcome;
                return await RecordAsync(current, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State,
                    $"The external result did not pass quality gate '{gate.Contract}' ({verdict.Outcome}: {failedCriteria}) and was not published.",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        var covered = IsCoveredBySandboxOrCalibration(agent.Settings, work.Gate);
        var heldForPerson = !covered;
        var holdReason = heldForPerson
            ? $"No sandbox or calibration record covers external agent '{agent.Settings.Name}'; held for a person's check before work item '{work.WorkItemName}' completes."
            : null;

        var version = current.State.Artifacts.Count(artifact => artifact.WorkItemName == work.WorkItemName) + 1;
        var provenance = new ExternalArtifactProvenance(agent.Settings.Name, result.TaskId, current.Delegation.CardHash, heldForPerson, holdReason);
        var publishCommand = new CommandEnvelope(
            new CommandId($"external-publish-{current.Ordinal}-execution-{current.State.Id.Value}"),
            $"external:{current.State.Id.Value}:{current.Ordinal}:publish",
            CommandTypes.PublishArtifact,
            TypeVersion: 1,
            new SubjectRef(SubjectKinds.Execution, current.State.Id.Value),
            current.State.Revision,
            issuer,
            tenant,
            current.State.Id,
            current.Correlation,
            null,
            new PublishArtifactPayload(work.WorkItemName, work.ArtifactType, ExternalOfferingId(agent.Settings.Name), content, version, provenance));
        var published = await _sender.SendAsync(publishCommand, cancellationToken).ConfigureAwait(false);
        if (!published.Accepted)
        {
            return await RecordAsync(current, "end", ExternalDelegationStatus.Failed, result.TaskId, result.State,
                $"The external result could not be published: {published.Message}", cancellationToken).ConfigureAwait(false);
        }

        if (published.State is not null)
        {
            current = current with { State = published.State };
        }

        return await RecordAsync(current, "end", ExternalDelegationStatus.Completed, result.TaskId, result.State, holdReason, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryExtractArtifact(
        AgentSendResult result, PlannedWork work, int maxBytes, out string content, out string refusal)
    {
        content = "";
        refusal = "";
        IReadOnlyList<AgentArtifactPart> parts;
        if (result.Artifacts is { Count: > 0 } artifacts)
        {
            parts = artifacts.SelectMany(artifact => artifact.Parts).ToArray();
        }
        else if (result.ReplyText is not null)
        {
            parts = [new AgentArtifactPart("text", "text/plain", result.ReplyText)];
        }
        else
        {
            refusal = $"The external agent returned no artifacts for work item '{work.WorkItemName}'.";
            return false;
        }

        if (parts.Count == 0)
        {
            refusal = $"The external agent returned no artifact parts for work item '{work.WorkItemName}'.";
            return false;
        }

        foreach (var part in parts)
        {
            if (!string.Equals(part.Kind, "text", StringComparison.OrdinalIgnoreCase) || part.Text is null)
            {
                var media = string.IsNullOrWhiteSpace(part.MediaType) ? "" : $", {part.MediaType}";
                refusal = $"The external agent returned an undeclared artifact part ('{part.Kind}'{media}); work item '{work.WorkItemName}' declares '{work.ArtifactType}'.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(part.MediaType) && !IsMediaTypeDeclared(work.ArtifactType, part.MediaType))
            {
                refusal = $"The external agent returned artifact media type '{part.MediaType}', which is not declared by work item '{work.WorkItemName}' ('{work.ArtifactType}').";
                return false;
            }
        }

        var joined = string.Join("\n", parts.Select(part => part.Text));
        var byteCount = Encoding.UTF8.GetByteCount(joined);
        if (byteCount > maxBytes || joined.Length > AdmissionPipeline.MaxPayloadChars)
        {
            refusal = $"The external agent's artifact ({byteCount} bytes) exceeds the {maxBytes}-byte size limit for work item '{work.WorkItemName}'.";
            return false;
        }

        content = joined;
        return true;
    }

    private static bool IsMediaTypeDeclared(string declaredArtifactType, string mediaType)
    {
        var normalized = mediaType.Split(';', 2)[0].Trim();
        if (normalized.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(normalized, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return declaredArtifactType.Contains("json", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsCoveredBySandboxOrCalibration(ExternalAgentEntry settings, GateDefinition? gate)
    {
        if (!settings.Sandboxed)
        {
            return false;
        }

        if (gate is null)
        {
            return true;
        }

        return gate.Criteria
            .Where(criterion => criterion.Mandatory)
            .All(criterion => criterion.Evaluation is BuiltInEvaluation
                || (criterion.Evaluation is ModelEvaluation model && (model.AgreementLowerBound ?? 0m) >= StandardLoop.MinimumAgreement));
    }

    private sealed class UnavailableInferenceGateway : IInferenceGateway
    {
        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) =>
            throw new InferenceException("No inference gateway is configured for quality gate model evaluation.");
    }

    private string? KeyOf(ExternalAgentDirectory.ExternalAgent agent) =>
        agent.Settings.KeyVariable is { } variable ? _readVariable(variable) : null;

    /// <summary>An agent's error text is its own: if it repeats the key, the key is taken out before anything records it.</summary>
    private static string Redact(string text, string? key) =>
        string.IsNullOrEmpty(key) ? text : text.Replace(key, "[key]", StringComparison.Ordinal);

    private static string? Trim(string? reason) =>
        reason is { Length: > AdmissionPipeline.MaxReasonLength } ? reason[..(AdmissionPipeline.MaxReasonLength - 1)] + "…" : reason;
}
