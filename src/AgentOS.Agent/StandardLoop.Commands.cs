using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentOS.Abstractions;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Sandbox;
using AgentOS.Gateways.Tools;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Agent;

/// <summary>
/// The built-in <c>run_command</c> tool (ADR-0058, decisions 5, 6 and 8). The journal holds the admitted request, then that the command
/// started, then how it ended. A run that resumes takes a recorded result; it starts a command that was admitted and never started; and it
/// records one that started and has no result as interrupted, and never runs it again.
/// </summary>
public sealed partial class StandardLoop
{
    /// <summary>The name the model uses to run a declared command.</summary>
    public const string RunCommandToolName = BuiltInTools.RunCommand;

    /// <summary>Test seam. Runs after a command's start is journaled and before the sandbox is asked to run it.</summary>
    public Action? AfterCommandStarted { get; set; }

    private static ToolDefinition RunCommandDefinition(IReadOnlyList<RunnableCommand> commands)
    {
        var lines = commands.Select(command => command.Parameters.Count == 0
            ? $"{command.Name} (no parameters)"
            : $"{command.Name} (parameters: {string.Join(", ", command.Parameters.Select(parameter => $"{parameter.Name}, a {parameter.Type} matching {parameter.Pattern}"))})");
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. commands.Select(command => (JsonNode?)command.Name)]) },
                ["parameters"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" } },
            },
            ["required"] = new JsonArray("command"),
        };
        return new ToolDefinition(
            RunCommandToolName,
            "Runs one of your application's commands in your copy of the workspace, without a network, and gives you its exit code and output. "
                + "Arguments: command, its name, and parameters, an object with a value for each of its parameters. The commands: " + string.Join("; ", lines) + ".",
            schema);
    }

    private async Task<(ExecutionState? State, LocalRunResult? Failed)> RunCommandAsync(
        AdmissionResult start,
        TenantId tenant,
        Principal agent,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        WorkStep step,
        ExecutionState state,
        string argumentsJson,
        string callKey,
        CancellationToken cancellationToken)
    {
        Task<(ExecutionState? State, LocalRunResult? Failed)> Refuse(int status, string why, ExecutionState at) => RecordToolAnswerAsync(
            start, tenant, issuer, executionId, correlationId, step, at, callKey, new ToolCallOutcome(status, why), cancellationToken, RunCommandToolName);

        if (!TryCommandArguments(argumentsJson, out var name, out var values))
        {
            return await Refuse(400, "run_command needs \"command\", the name of a command, and \"parameters\", an object with a text for each of its parameters.", state).ConfigureAwait(false);
        }

        if (state.CapabilityCallOf(step.WorkItemName, callKey) is null)
        {
            var approval = ApprovalOf(state, step.WorkItemName, callKey);
            if (approval is null)
            {
                var asked = await SubmitAsync(tenant, agent, executionId, correlationId,
                    commandId: CommandIdFor("run-command-" + callKey, executionId, step.WorkItemName),
                    key: "run-command:" + executionId.Value + ":" + step.WorkItemName + ":" + callKey,
                    type: CommandTypes.RunCommand,
                    revision: state.Revision,
                    payload: new RunCommandPayload(step.WorkItemName, name, values, callKey),
                    cancellationToken).ConfigureAwait(false);
                state = asked.State ?? state;
                approval = ApprovalOf(state, step.WorkItemName, callKey);
                if (!asked.Accepted && approval is null)
                {
                    return IsRefusal(asked)
                        ? await Refuse(403, $"{asked.Rule}: {asked.Message}", state).ConfigureAwait(false)
                        : (null, new LocalRunResult(false, start, null, null, asked.Message, state, asked));
                }
            }

            if (state.CapabilityCallOf(step.WorkItemName, callKey) is null && approval is not null)
            {
                if (approval.IsPending)
                {
                    return (null, Failure(start, state, $"'{step.WorkItemName}' is waiting for approval '{approval.Id}' from role '{approval.Role}' to run the command '{name}'."));
                }

                // The host may have stopped between the decision and its effect; finishing it again changes nothing if it was done.
                await _pipeline.RecoverApprovalResolutionAsync(tenant, new PendingApprovalResolution(executionId, approval.Id), cancellationToken).ConfigureAwait(false);
                state = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) ?? state;
                if (state.CapabilityCallOf(step.WorkItemName, callKey) is null)
                {
                    var last = ApprovalOf(state, step.WorkItemName, callKey)!;
                    return last.IsPending
                        ? (null, Failure(start, state, $"'{step.WorkItemName}' is waiting for approval '{last.Id}' from role '{last.Role}' to run the command '{name}'."))
                        : await Refuse(403, last.Status == ApprovalStatus.Approved
                            ? $"The command '{name}' was approved, and then refused when it was checked again."
                            : $"The command '{name}' was not approved." + (string.IsNullOrWhiteSpace(last.Reason) ? "" : " The reason given: " + last.Reason), state).ConfigureAwait(false);
                }
            }
        }

        var scope = new SandboxScope(tenant.Value, executionId.Value);
        if (state.CapabilityCallOf(step.WorkItemName, BuiltInTools.StartedKey(callKey)) is not null)
        {
            try
            {
                if (_sandbox is not null)
                {
                    await _sandbox.StopAsync(scope, callKey, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (SandboxException ex)
            {
                return (null, Failure(start, state, $"The command '{name}' was cut off, and it is not certain that it stopped: {ex.Message}"));
            }

            return await EndCommandAsync(start, tenant, issuer, executionId, correlationId, step, state, callKey, CommandRunOutcomes.Interrupted, null, TimeSpan.Zero, "", cancellationToken).ConfigureAwait(false);
        }

        if (_sandbox is null || step.Commands?.FirstOrDefault(command => command.Name == name) is not { } runnable)
        {
            // Admitted, never started, and nothing here can run it. Another host may, so it stays open.
            return (null, Failure(start, state, $"The command '{name}' was admitted, but this run has no sandbox to run it in."));
        }

        var used = WorkspaceWasUsed(state, runnable.Workspace.Name);
        var begun = await SubmitAsync(tenant, issuer, executionId, correlationId,
            commandId: CommandIdFor("begin-command-" + callKey, executionId, step.WorkItemName),
            key: "begin-command:" + executionId.Value + ":" + step.WorkItemName + ":" + callKey,
            type: CommandTypes.BeginCommandRun,
            revision: state.Revision,
            payload: new BeginCommandRunPayload(step.WorkItemName, callKey),
            cancellationToken).ConfigureAwait(false);
        if (!begun.Accepted || begun.Duplicate || begun.State is null)
        {
            // A duplicate means another host has just started it, so this one must not.
            return (null, new LocalRunResult(false, start, null, null, begun.Duplicate ? $"The command '{name}' was started by another run." : begun.Message, begun.State, Rejection: begun.Accepted ? null : begun));
        }

        state = begun.State;
        AfterCommandStarted?.Invoke();
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await _sandbox.RunAsync(scope, callKey, runnable.With(values), used, cancellationToken).ConfigureAwait(false);
            var outcome = result.Outcome switch
            {
                SandboxOutcome.Stopped => CommandRunOutcomes.Stopped,
                SandboxOutcome.OutOfMemory => CommandRunOutcomes.OutOfMemory,
                _ => CommandRunOutcomes.Exited,
            };
            return await EndCommandAsync(start, tenant, issuer, executionId, correlationId, step, state, callKey, outcome, result.ExitCode, result.Duration, result.Output, cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxException ex)
        {
            return await EndCommandAsync(start, tenant, issuer, executionId, correlationId, step, state, callKey, CommandRunOutcomes.Failed, null, watch.Elapsed, Shorten(ex.Message), cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxOutcomeUnknownException ex)
        {
            // Left open: a later run makes sure it is dead before it records it as interrupted.
            return (null, Failure(start, state, ex.Message));
        }
    }

    private async Task<(ExecutionState? State, LocalRunResult? Failed)> EndCommandAsync(
        AdmissionResult start, TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep step, ExecutionState state,
        string callKey, string outcome, int? exitCode, TimeSpan duration, string output, CancellationToken cancellationToken)
    {
        var kept = output.Length <= AdmissionPipeline.MaxCommandOutputChars ? output : output[..AdmissionPipeline.MaxCommandOutputChars];
        var ended = await SubmitAsync(tenant, issuer, executionId, correlationId,
            commandId: CommandIdFor("end-command-" + callKey, executionId, step.WorkItemName),
            key: "end-command:" + executionId.Value + ":" + step.WorkItemName + ":" + callKey,
            type: CommandTypes.CompleteCommandRun,
            revision: state.Revision,
            payload: new CompleteCommandRunPayload(step.WorkItemName, callKey, outcome, exitCode, (long)duration.TotalMilliseconds, kept),
            cancellationToken).ConfigureAwait(false);
        return !ended.Accepted || ended.State is null
            ? (null, new LocalRunResult(false, start, null, null, ended.Message, ended.State, ended))
            : (ended.State, null);
    }

    /// <summary>True when an earlier command of the execution ran in this workspace, by any agent, and may have changed it.</summary>
    private bool WorkspaceWasUsed(ExecutionState state, string workspace) =>
        state.ModelCalls.Any(call => (call.ToolRequests ?? []).Any(request =>
            request.Name == RunCommandToolName
            // 503 means the sandbox could not start it, so it changed nothing.
            && state.CapabilityCallOf(call.WorkItemName, ToolCallKey(call.Turn, request.Id)) is { EffectClass: AdmissionActions.CommandRun, Status: not null and not 503 }
            && TryCommandArguments(request.ArgumentsJson, out var name, out _)
            && _pipeline.WorkspaceOf(name) == workspace));

    /// <summary>The newest approval asked for this tool call; an approval can lead to a second one, at the policy stage.</summary>
    private static ApprovalRequest? ApprovalOf(ExecutionState state, string workItem, string callKey) =>
        (state.Approvals ?? []).LastOrDefault(approval => approval.Command.Payload switch
        {
            RunCommandPayload asked => asked.WorkItemName == workItem && asked.CallKey == callKey,
            InvokeCapabilityPayload asked => asked.WorkItemName == workItem && asked.IdempotencyKey == callKey,
            _ => false,
        });

    /// <summary>Only a refusal of the call itself is an answer to the model; anything else is the runtime's own trouble.</summary>
    private static bool IsRefusal(AdmissionResult result) =>
        !result.Accepted && result.DecidingStage is AdmissionStage.Autonomy or AdmissionStage.Policy or AdmissionStage.Permission or AdmissionStage.Envelope;

    private static bool TryCommandArguments(string json, out string name, out IReadOnlyDictionary<string, string> values)
    {
        name = "";
        values = new Dictionary<string, string>();
        if (!TryArguments(json, out var arguments) || NodeText(arguments.GetValueOrDefault("command")) is not { } command)
        {
            return false;
        }

        name = command;
        if (arguments.GetValueOrDefault("parameters") is not { } given)
        {
            return true;
        }

        if (given is not JsonObject members)
        {
            return false;
        }

        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, node) in members)
        {
            if (node is not JsonValue value)
            {
                return false;
            }

            // A model may write a number or true without quotes; its text is what the declared type and pattern check.
            texts[key] = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        }

        values = texts;
        return true;
    }
}
