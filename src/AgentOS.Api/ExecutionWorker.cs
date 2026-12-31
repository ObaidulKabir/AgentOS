using System.Collections.Concurrent;
using System.Threading.Channels;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Api;

/// <summary>The application this host runs, the gateway its model calls go through, and the offering pinned for them.</summary>
/// <param name="Package">The checked package the application was read from, or null when it was compiled from source (ADR-0045).</param>
public sealed record HostedApplication(
    Deployment Deployment, IInferenceGateway Gateway, string PinnedOfferingId, decimal? ReserveUsd = null, ModelSelection? Selection = null,
    PackageRef? Package = null);

/// <summary>One execution to run. <see cref="Opening"/> is the caller's start command, re-sent to join the execution.</summary>
public sealed record ExecutionRun(ExecutionId ExecutionId, CorrelationId CorrelationId, string Input, ExecutionStart Opening)
{
    internal long? QuestionResumeRevision { get; init; }
}

/// <summary>
/// Runs executions started over REST in the background, under the deployment's governance.
/// An execution is worked on by at most one run at a time. A run is idempotent (ADR-0014), so a
/// repeated start of an execution that is still running but not being worked on resumes it.
/// </summary>
public sealed class ExecutionWorker : BackgroundService
{
    public const int MaxConcurrentExecutions = 8;

    private readonly Channel<ExecutionRun> _queue = Channel.CreateUnbounded<ExecutionRun>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<ExecutionId, byte> _claimed = new();
    private readonly ConcurrentDictionary<ExecutionId, ExecutionRun> _runs = new();
    private readonly ConcurrentDictionary<Task, byte> _active = new();
    private readonly SemaphoreSlim _slots = new(MaxConcurrentExecutions);
    private readonly HostedApplication _application;
    private readonly LocalWorkRunner _runner;
    private readonly ILogger<ExecutionWorker> _logger;
    private readonly IQuestionResumeStore? _questions;

    public ExecutionWorker(
        HostedApplication application, AdmissionPipeline pipeline, ILogger<ExecutionWorker> logger,
        IModelOutputRelay? output = null, IQuestionResumeStore? questions = null)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _runner = new LocalWorkRunner(pipeline ?? throw new ArgumentNullException(nameof(pipeline)), application.Gateway, output: output);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _questions = questions;
    }

    /// <summary>Queues <paramref name="run"/>; false when that execution is already queued or running.</summary>
    public bool TryRun(ExecutionRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        _runs[run.ExecutionId] = run;
        if (!_claimed.TryAdd(run.ExecutionId, 0))
        {
            return false;
        }

        if (_queue.Writer.TryWrite(run))
        {
            return true;
        }

        _claimed.TryRemove(run.ExecutionId, out _);
        return false;
    }

    /// <summary>Resumes an execution that previously ran on this host (for example after a person answers a question).</summary>
    public bool TryResume(ExecutionId executionId) =>
        _runs.TryGetValue(executionId, out var run) && TryRun(run);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var run in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await _slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                var task = Task.Run(() => RunOneAsync(run, stoppingToken), CancellationToken.None);
                _active.TryAdd(task, 0);
                _ = task.ContinueWith(done => _active.TryRemove(done, out _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Cancels running executions and waits for them to stop; each one stays resumable.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(_active.Keys).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunOneAsync(ExecutionRun run, CancellationToken stoppingToken)
    {
        try
        {
            var deployment = _application.Deployment;
            var result = await _runner.RunPlanAsync(
                deployment.Tenant,
                deployment.Host,
                run.ExecutionId,
                run.CorrelationId,
                deployment.PlanWith(_application.PinnedOfferingId, _application.ReserveUsd),
                run.Input,
                run.Opening,
                stoppingToken,
                deployment.ThresholdSwitches,
                _application.Selection,
                deployment.Spaces,
                deployment.Reactions,
                deployment.WallTime,
                deployment.OutcomeWith(_application.ReserveUsd)).ConfigureAwait(false);
            if (run.QuestionResumeRevision is { } revision && result.State is { } state && state.Revision >= revision && _questions is not null)
            {
                // A crash before this point leaves the wakeup durable, and a newer answer can't be acknowledged by this run.
                await _questions.AcknowledgeQuestionResumeAsync(run.ExecutionId, revision, stoppingToken).ConfigureAwait(false);
            }

            if (result.QuestionPending || result.ApprovalPending)
            {
                _logger.LogInformation("Execution {ExecutionId} waits for a person: {Waiting}", run.ExecutionId.Value, result.Failure);
            }
            else if (!result.Completed)
            {
                _logger.LogWarning("Execution {ExecutionId} stopped: {Failure}", run.ExecutionId.Value, result.Failure);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Execution {ExecutionId} stopped unexpectedly; starting it again resumes it.", run.ExecutionId.Value);
        }
        finally
        {
            _claimed.TryRemove(run.ExecutionId, out _);
            _slots.Release();
        }
    }
}
