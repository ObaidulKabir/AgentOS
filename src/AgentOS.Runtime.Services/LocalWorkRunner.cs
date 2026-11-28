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
/// Starts an execution, asks the inference gateway once, and publishes the response as an
/// admitted artifact. The kernel never calls the gateway. A second run of the same execution
/// and work item sees the published artifact and does not call the gateway again. A crash
/// between the call and the publish is not journaled yet; that is the step journal's job.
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

        InferenceResponse inference;
        try
        {
            inference = _gateway.Complete(new InferenceRequest(step.PinnedOfferingId, step.WorkItemName, step.Instruction, step.InputText));
        }
        catch (InferenceException ex)
        {
            return new LocalRunResult(false, start, null, null, ex.Message);
        }

        if (inference.OfferingId != step.PinnedOfferingId)
        {
            return new LocalRunResult(false, start, null, inference, "The gateway answered with a different offering than the one pinned for this run.");
        }

        var publish = _pipeline.Submit(Command(
            tenant, issuer, executionId, correlationId,
            commandId: "publish-" + executionId.Value,
            key: "publish:" + executionId.Value + ":" + step.WorkItemName,
            type: CommandTypes.PublishArtifact,
            revision: start.State.Revision,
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
