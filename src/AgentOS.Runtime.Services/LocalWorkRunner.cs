using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Runs one declared work item through <see cref="StandardLoop"/>. Kept here so local hosts
/// share one entry point. The kernel never calls the gateway.
/// </summary>
public sealed class LocalWorkRunner
{
    private readonly StandardLoop _loop;

    public LocalWorkRunner(AdmissionPipeline pipeline, IInferenceGateway gateway)
    {
        _loop = new StandardLoop(pipeline, gateway);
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

    public LocalRunResult Run(TenantId tenant, Principal issuer, ExecutionId executionId, CorrelationId correlationId, WorkStep step) =>
        _loop.Run(tenant, issuer, executionId, correlationId, step);
}
