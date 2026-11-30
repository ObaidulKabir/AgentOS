using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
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

    public LocalWorkRunner(AdmissionPipeline pipeline, IInferenceGateway gateway)
    {
        _loop = new StandardLoop(pipeline, gateway);
        _sender = new CommandSender(pipeline);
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
        _loop.RunAsync(tenant, issuer, executionId, correlationId, step, cancellationToken);

    /// <summary>
    /// Runs every work item of <paramref name="plan"/> on one execution, then completes the
    /// execution. Each item starts as soon as the items it depends on have published, so items
    /// that do not depend on each other run concurrently. An item whose argument names an
    /// earlier item receives that item's artifact as its input. A completed item is not run
    /// again (ADR-0014). The plan must list every dependency before the items that need it.
    /// The result is the first failure in plan order, or the last item's result once the
    /// execution is completed.
    /// </summary>
    public async Task<LocalRunResult> RunPlanAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        IReadOnlyList<PlannedWork> plan,
        string applicationInput,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Count == 0)
        {
            throw new ArgumentException("A plan needs at least one work item.", nameof(plan));
        }

        var inPlan = plan.Select(item => item.WorkItemName).ToHashSet(StringComparer.Ordinal);
        var runs = new Dictionary<string, Task<LocalRunResult>>(StringComparer.Ordinal);
        foreach (var item in plan)
        {
            var dependencies = new List<(string Name, Task<LocalRunResult> Run)>();
            foreach (var name in item.DependsOn.Where(inPlan.Contains))
            {
                if (!runs.TryGetValue(name, out var run))
                {
                    throw new ArgumentException($"'{item.WorkItemName}' depends on '{name}', which the plan lists later.", nameof(plan));
                }

                dependencies.Add((name, run));
            }

            // Task.Run so a root item does not run to completion here before its siblings start.
            runs[item.WorkItemName] = Task.Run(
                () => RunWhenReadyAsync(tenant, issuer, executionId, correlationId, item, dependencies, applicationInput, cancellationToken),
                cancellationToken);
        }

        var results = await Task.WhenAll(runs.Values).ConfigureAwait(false);
        foreach (var item in plan)
        {
            var result = await runs[item.WorkItemName].ConfigureAwait(false);
            if (!result.Completed)
            {
                return result;
            }
        }

        var last = await runs[plan[^1].WorkItemName].ConfigureAwait(false);
        var completed = await _sender.SendAsync(new CommandEnvelope(
            new CommandId("complete-execution-" + executionId.Value),
            "complete:execution:" + executionId.Value,
            CommandTypes.CompleteExecution,
            TypeVersion: 1,
            new SubjectRef(SubjectKinds.Execution, executionId.Value),
            results.Max(result => result.State?.Revision ?? 0),
            issuer,
            tenant,
            executionId,
            correlationId,
            null,
            new CompleteExecutionPayload()), cancellationToken).ConfigureAwait(false);

        return completed.Accepted
            ? last with { State = completed.State }
            : last with { Completed = false, Failure = completed.Message, State = completed.State };
    }

    private async Task<LocalRunResult> RunWhenReadyAsync(
        TenantId tenant,
        Principal issuer,
        ExecutionId executionId,
        CorrelationId correlationId,
        PlannedWork item,
        IReadOnlyList<(string Name, Task<LocalRunResult> Run)> dependencies,
        string applicationInput,
        CancellationToken cancellationToken)
    {
        var published = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, run) in dependencies)
        {
            var result = await run.ConfigureAwait(false);
            if (!result.Completed || result.Inference is null)
            {
                return result;
            }

            published[name] = result.Inference.Content;
        }

        return await _loop.RunAsync(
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
                item.PinnedOfferingId),
            cancellationToken).ConfigureAwait(false);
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
