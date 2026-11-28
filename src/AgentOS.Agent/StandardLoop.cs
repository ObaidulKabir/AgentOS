using AgentOS.Abstractions;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Agent;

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
/// The T0 reasoning loop for one work item. It admits a step, journals the model call before
/// sending it, publishes the response, and then completes the step. The kernel never calls the
/// gateway. A later run continues the open step and reuses a journaled response (ADR-0014).
/// </summary>
public sealed class StandardLoop
{
    private readonly AdmissionPipeline _pipeline;
    private readonly IInferenceGateway _gateway;

    public StandardLoop(AdmissionPipeline pipeline, IInferenceGateway gateway)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
    }

    /// <summary>Test seam. Runs after the response is journaled and before the artifact is published.</summary>
    public Action? BeforePublish { get; set; }

    /// <summary>Test seam. Runs after the artifact is published and before the step is completed.</summary>
    public Action? BeforeStepComplete { get; set; }

    public LocalRunResult Run(TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep step)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(step);

        var start = Submit(tenant, issuer, executionId, correlationId,
            commandId: "start-" + executionId.Value,
            key: "start:" + executionId.Value,
            type: CommandTypes.StartExecution,
            revision: null,
            payload: new StartExecutionPayload(step.ApplicationName));

        if (!start.Accepted || start.State is null)
        {
            return new LocalRunResult(false, start, null, null, start.Message);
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

            return new LocalRunResult(true, start, null, new InferenceResponse(done.OfferingId, done.Content), null);
        }

        if (journalStep is null)
        {
            var opened = Submit(tenant, issuer, executionId, correlationId,
                commandId: "begin-step-" + executionId.Value,
                key: "begin:step:" + executionId.Value + ":" + step.WorkItemName,
                type: CommandTypes.BeginStep,
                revision: state.Revision,
                payload: new BeginStepPayload(step.WorkItemName, 1));
            if (!opened.Accepted || opened.State is null)
            {
                return new LocalRunResult(false, start, null, null, opened.Message);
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
            var called = CallModel(start, tenant, agent, executionId, correlationId, step, state, out inference, out var failed);
            if (failed is not null || called is null)
            {
                return failed ?? new LocalRunResult(false, start, null, null, "The model call did not finish.");
            }

            state = called;
            BeforePublish?.Invoke();
            publish = Submit(tenant, agent, executionId, correlationId,
                commandId: "publish-" + executionId.Value,
                key: "publish:" + executionId.Value + ":" + step.WorkItemName,
                type: CommandTypes.PublishArtifact,
                revision: state.Revision,
                payload: new PublishArtifactPayload(step.WorkItemName, step.ArtifactType, inference.OfferingId, inference.Content));
            if (!publish.Accepted || publish.State is null)
            {
                return new LocalRunResult(false, start, publish, inference, publish.Message);
            }

            state = publish.State;
        }

        BeforeStepComplete?.Invoke();
        var closed = Submit(tenant, issuer, executionId, correlationId,
            commandId: "complete-step-" + executionId.Value,
            key: "complete:step:" + executionId.Value + ":" + step.WorkItemName,
            type: CommandTypes.CompleteStep,
            revision: state.Revision,
            payload: new CompleteStepPayload(step.WorkItemName));
        return new LocalRunResult(closed.Accepted, start, publish, inference, closed.Accepted ? null : closed.Message);
    }

    private ExecutionState? CallModel(
        AdmissionResult start,
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        WorkStep step,
        ExecutionState state,
        out InferenceResponse inference,
        out LocalRunResult? failed)
    {
        inference = null!;
        var callKey = "model:" + executionId.Value + ":" + step.WorkItemName;
        var journal = state.ModelCalls.FirstOrDefault(c => c.WorkItemName == step.WorkItemName);
        if (journal is null)
        {
            var begun = Submit(tenant, issuer, executionId, correlationId,
                commandId: "begin-" + executionId.Value,
                key: "begin:" + callKey,
                type: CommandTypes.BeginModelCall,
                revision: state.Revision,
                payload: new BeginModelCallPayload(step.WorkItemName, step.PinnedOfferingId, callKey));
            if (!begun.Accepted || begun.State is null)
            {
                failed = new LocalRunResult(false, start, null, null, begun.Message);
                return null;
            }

            state = begun.State;
            journal = state.ModelCalls.FirstOrDefault(c => c.WorkItemName == step.WorkItemName);
        }

        if (journal is null || journal.OfferingId != step.PinnedOfferingId)
        {
            failed = new LocalRunResult(false, start, null, null, "The journaled model call does not match this run.");
            return null;
        }

        if (journal.Content is not null)
        {
            inference = new InferenceResponse(journal.OfferingId, journal.Content);
            failed = null;
            return state;
        }

        try
        {
            inference = _gateway.Complete(new InferenceRequest(
                step.PinnedOfferingId, step.WorkItemName, step.Instruction, step.InputText, journal.IdempotencyKey));
        }
        catch (InferenceException ex)
        {
            failed = new LocalRunResult(false, start, null, null, ex.Message);
            return null;
        }

        if (inference.OfferingId != step.PinnedOfferingId)
        {
            failed = new LocalRunResult(false, start, null, inference, "The gateway answered with a different offering than the one pinned for this run.");
            return null;
        }

        var completed = Submit(tenant, issuer, executionId, correlationId,
            commandId: "complete-" + executionId.Value,
            key: "complete:" + callKey,
            type: CommandTypes.CompleteModelCall,
            revision: state.Revision,
            payload: new CompleteModelCallPayload(step.WorkItemName, inference.OfferingId, inference.Content));
        if (!completed.Accepted || completed.State is null)
        {
            failed = new LocalRunResult(false, start, null, inference, completed.Message);
            return null;
        }

        failed = null;
        return completed.State;
    }

    private AdmissionResult Submit(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        string commandId,
        string key,
        string type,
        long? revision,
        CommandPayload payload) =>
        _pipeline.Submit(new CommandEnvelope(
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
            payload));
}
