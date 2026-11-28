using AgentOS.Abstractions;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;

namespace AgentOS.Runtime.Services;

/// <summary>One declared work item plus the text and pinned offering a local run will use.</summary>
public sealed record WorkStep(
    string ApplicationName,
    string WorkItemName,
    string Assignee,
    string Instruction,
    string InputText,
    string ArtifactType,
    string PinnedOfferingId);

public sealed record LocalRunResult(
    bool Completed,
    AdmissionResult Start,
    AdmissionResult? Publish,
    InferenceResponse? Inference,
    string? Failure);

/// <summary>
/// Starts an execution, journals a model call before sending it, and publishes the response
/// as an admitted artifact. The kernel never calls the gateway. A later run reuses a journaled
/// response and, if the response was not journaled, repeats the call with the same idempotency
/// key so the gateway returns the first result (ADR-0014).
/// </summary>
public sealed class LocalWorkRunner
{
    private readonly AdmissionPipeline _pipeline;
    private readonly IInferenceGateway _gateway;

    public LocalWorkRunner(AdmissionPipeline pipeline, IInferenceGateway gateway)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
    }

    /// <summary>Test seam. Runs after the response is journaled and before the artifact is published.</summary>
    public Action? BeforePublish { get; set; }

    public LocalRunResult Run(TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep step)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(step);

        var start = _pipeline.Submit(Command(
            tenant, issuer, executionId, correlationId,
            commandId: "start-" + executionId.Value,
            key: "start:" + executionId.Value,
            type: CommandTypes.StartExecution,
            revision: null,
            payload: new StartExecutionPayload(step.ApplicationName)));

        if (!start.Accepted || start.State is null)
        {
            return new LocalRunResult(false, start, null, null, start.Message);
        }

        var already = start.State.Artifacts.FirstOrDefault(a => a.WorkItemName == step.WorkItemName);
        if (already is not null)
        {
            return new LocalRunResult(true, start, null, new InferenceResponse(already.OfferingId, already.Content), null);
        }

        var callKey = "model:" + executionId.Value + ":" + step.WorkItemName;
        var begun = _pipeline.Submit(Command(
            tenant, issuer, executionId, correlationId,
            commandId: "begin-" + executionId.Value,
            key: "begin:" + callKey,
            type: CommandTypes.BeginModelCall,
            revision: start.State.Revision,
            payload: new BeginModelCallPayload(step.WorkItemName, step.PinnedOfferingId, callKey)));
        if (!begun.Accepted || begun.State is null)
        {
            return new LocalRunResult(false, start, null, null, begun.Message);
        }

        var journal = begun.State.ModelCalls.FirstOrDefault(c => c.WorkItemName == step.WorkItemName);
        if (journal is null || journal.OfferingId != step.PinnedOfferingId)
        {
            return new LocalRunResult(false, start, null, null, "The journaled model call does not match this run.");
        }

        InferenceResponse inference;
        var revision = begun.State.Revision;
        if (journal.Content is not null)
        {
            inference = new InferenceResponse(journal.OfferingId, journal.Content);
        }
        else
        {
            try
            {
                inference = _gateway.Complete(new InferenceRequest(
                    step.PinnedOfferingId, step.WorkItemName, step.Instruction, step.InputText, journal.IdempotencyKey));
            }
            catch (InferenceException ex)
            {
                return new LocalRunResult(false, start, null, null, ex.Message);
            }

            if (inference.OfferingId != step.PinnedOfferingId)
            {
                return new LocalRunResult(false, start, null, inference, "The gateway answered with a different offering than the one pinned for this run.");
            }

            var completed = _pipeline.Submit(Command(
                tenant, issuer, executionId, correlationId,
                commandId: "complete-" + executionId.Value,
                key: "complete:" + callKey,
                type: CommandTypes.CompleteModelCall,
                revision: revision,
                payload: new CompleteModelCallPayload(step.WorkItemName, inference.OfferingId, inference.Content)));
            if (!completed.Accepted || completed.State is null)
            {
                return new LocalRunResult(false, start, null, inference, completed.Message);
            }

            revision = completed.State.Revision;
        }

        BeforePublish?.Invoke();
        var publish = _pipeline.Submit(Command(
            tenant, issuer, executionId, correlationId,
            commandId: "publish-" + executionId.Value,
            key: "publish:" + executionId.Value + ":" + step.WorkItemName,
            type: CommandTypes.PublishArtifact,
            revision: revision,
            payload: new PublishArtifactPayload(step.WorkItemName, step.ArtifactType, inference.OfferingId, inference.Content)));

        return new LocalRunResult(publish.Accepted, start, publish, inference, publish.Accepted ? null : publish.Message);
    }

    private static CommandEnvelope Command(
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
