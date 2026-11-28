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

    /// <summary>
    /// Runs each work item in the given order on one execution. A later item whose argument
    /// names an earlier item receives that item's artifact as its input. A completed item is
    /// not run again (ADR-0014).
    /// </summary>
    public LocalRunResult RunSequence(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        IReadOnlyList<PlannedWork> plan,
        string applicationInput)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var published = new Dictionary<string, string>(StringComparer.Ordinal);
        LocalRunResult? last = null;
        foreach (var item in plan)
        {
            var result = Run(
                tenant,
                issuer,
                executionId,
                correlationId,
                new WorkStep(
                    item.ApplicationName,
                    item.WorkItemName,
                    item.Assignee,
                    item.Instruction,
                    WorkInputs.For(item.ArgumentSources, item.DependsOn, applicationInput, published),
                    item.ArtifactType,
                    item.PinnedOfferingId));
            if (!result.Completed || result.Inference is null)
            {
                return result;
            }

            published[item.WorkItemName] = result.Inference.Content;
            last = result;
        }

        return last ?? throw new InvalidOperationException("A plan needs at least one work item.");
    }
}

/// <summary>One planned work item, in the order it should run.</summary>
public sealed record PlannedWork(
    string ApplicationName,
    string WorkItemName,
    string Assignee,
    string Instruction,
    string ArtifactType,
    string PinnedOfferingId,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> ArgumentSources);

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

    private static bool Mentions(string source, string name) =>
        source.Equals(name, StringComparison.Ordinal)
        || source.Contains(name + ".", StringComparison.Ordinal);
}
