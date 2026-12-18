using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.EventFabric;

/// <summary>
/// Dispatches committed execution events to an application's compiled AOL reactions (AOL §8,
/// ADR-0004, ADR-0016, ADR-0047). Every reaction command is issued as the application's reactor
/// principal (<c>application:&lt;Name&gt;</c>, <see cref="CommandOrigin.Application"/>) with an
/// idempotency key derived from the reaction id, the statement's 1-based position, and the
/// triggering event's id, so at-least-once delivery and execution resume never repeat an effect.
/// </summary>
public sealed class ReactionDispatcher
{
    public const int DefaultMaxCommandsPerDispatch = 64;
    private const int MaxRevisionRetries = 100;

    private readonly AdmissionPipeline _pipeline;
    private readonly Principal _reactor;
    private readonly IReadOnlyList<CompiledReaction> _reactions;
    private readonly int _maxCommandsPerDispatch;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastProcessedSequence;

    public ReactionDispatcher(
        AdmissionPipeline pipeline,
        string applicationName,
        IReadOnlyList<CompiledReaction> reactions,
        int maxCommandsPerDispatch = DefaultMaxCommandsPerDispatch)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        if (string.IsNullOrWhiteSpace(applicationName))
        {
            throw new ArgumentException("An application name is required.", nameof(applicationName));
        }

        if (maxCommandsPerDispatch < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCommandsPerDispatch), "Reaction command budget must be at least 1.");
        }

        _reactor = ReactorPrincipal(applicationName);
        _reactions = reactions ?? throw new ArgumentNullException(nameof(reactions));
        _maxCommandsPerDispatch = maxCommandsPerDispatch;
    }

    /// <summary>Who an application's reactions act as. Commands pass admission like any other (AOL-07).</summary>
    public static Principal ReactorPrincipal(string applicationName) =>
        new(new PrincipalId("application:" + applicationName), CommandOrigin.Application);

    /// <summary>
    /// Deterministic idempotency key for one reaction statement triggered by one event (AOL §8.3, ADR-0047).
    /// </summary>
    public static string IdempotencyKey(string reactionId, int statementPosition, EventId eventId) =>
        $"reaction:{reactionId}:stmt:{statementPosition}:event:{eventId.Value}";

    /// <summary>
    /// Reads new events from <paramref name="executionId"/>'s ordered event stream and dispatches
    /// every matching reaction, draining any events produced by those reactions up to the command budget.
    /// </summary>
    public async Task<ReactionDispatchResult> DispatchAsync(
        TenantId tenant,
        ExecutionId executionId,
        CorrelationId correlationId,
        ExecutionState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (_reactions.Count == 0)
        {
            return new ReactionDispatchResult(state, [], BudgetReached: false);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) ?? state;
            var results = new List<ReactionCommandResult>();
            var issued = 0;
            var budgetReached = false;

            while (!budgetReached)
            {
                var events = await _pipeline.ExecutionEventsAsync(executionId, _lastProcessedSequence, cancellationToken).ConfigureAwait(false);
                if (events.Count == 0)
                {
                    break;
                }

                foreach (var ev in events)
                {
                    _lastProcessedSequence = ev.Sequence;
                    (current, issued, budgetReached) = await DeliverOneAsync(
                        tenant, executionId, correlationId, ev, current, issued, results, cancellationToken).ConfigureAwait(false);
                    if (budgetReached)
                    {
                        break;
                    }
                }
            }

            return new ReactionDispatchResult(current, results, budgetReached);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Delivers one specific event to matching reactions directly. Delivering the same event twice
    /// produces the same idempotency keys and has at most one effect (ADR-0016, ADR-0047).
    /// </summary>
    public async Task<ReactionDispatchResult> DispatchEventAsync(
        TenantId tenant,
        ExecutionId executionId,
        CorrelationId correlationId,
        EventEnvelope ev,
        ExecutionState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ev);
        ArgumentNullException.ThrowIfNull(state);
        if (_reactions.Count == 0)
        {
            return new ReactionDispatchResult(state, [], BudgetReached: false);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) ?? state;
            var results = new List<ReactionCommandResult>();
            var (updated, _, budgetReached) = await DeliverOneAsync(
                tenant, executionId, correlationId, ev, current, issued: 0, results, cancellationToken).ConfigureAwait(false);
            return new ReactionDispatchResult(updated, results, budgetReached);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(ExecutionState State, int Issued, bool BudgetReached)> DeliverOneAsync(
        TenantId tenant,
        ExecutionId executionId,
        CorrelationId correlationId,
        EventEnvelope ev,
        ExecutionState current,
        int issued,
        List<ReactionCommandResult> results,
        CancellationToken cancellationToken)
    {
        foreach (var reaction in _reactions)
        {
            if (!reaction.MatchesEvent(ev.Type) || !reaction.Guard.Matches(ev))
            {
                continue;
            }

            foreach (var statement in reaction.Statements)
            {
                if (issued >= _maxCommandsPerDispatch)
                {
                    return (current, issued, true);
                }

                var key = IdempotencyKey(reaction.Id, statement.Position, ev.Id);
                var (commandType, payload) = BuildPayload(statement.Action);
                var command = new CommandEnvelope(
                    new CommandId(key),
                    key,
                    commandType,
                    TypeVersion: 1,
                    new SubjectRef(SubjectKinds.Execution, executionId.Value),
                    current.Revision,
                    _reactor,
                    tenant,
                    executionId,
                    correlationId,
                    ev.Id.Value,
                    payload);

                var outcome = await SendWithRetryAsync(command, cancellationToken).ConfigureAwait(false);
                if (!outcome.Duplicate)
                {
                    issued++;
                }

                current = outcome.State
                    ?? await _pipeline.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false)
                    ?? current;
                results.Add(new ReactionCommandResult(reaction.Id, statement.Position, ev.Id, key, outcome));
            }
        }

        return (current, issued, false);
    }

    private async Task<AdmissionResult> SendWithRetryAsync(CommandEnvelope command, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await _pipeline.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
            if (!result.IsRetryableConflict
                || command.ExpectedRevision is null
                || result.State is null
                || attempt >= MaxRevisionRetries)
            {
                return result;
            }

            command = command with { ExpectedRevision = result.State.Revision };
        }
    }

    private static (string Type, CommandPayload Payload) BuildPayload(ReactionAction action) => action switch
    {
        SwitchProfileAction sw => (CommandTypes.SwitchAgentProfile, new SwitchAgentProfilePayload(sw.Agent, sw.Profile)),
        CancelExecutionAction cancel => (CommandTypes.CancelExecution, new CancelExecutionPayload(cancel.Reason)),
        _ => throw new InvalidOperationException($"Unsupported reaction action '{action.GetType().Name}'."),
    };
}

/// <summary>One command submitted by <see cref="ReactionDispatcher"/> and its admission outcome.</summary>
public sealed record ReactionCommandResult(
    string ReactionId,
    int StatementPosition,
    EventId TriggeringEventId,
    string IdempotencyKey,
    AdmissionResult Outcome);

/// <summary>The state and outcomes produced by one dispatch pass.</summary>
public sealed record ReactionDispatchResult(
    ExecutionState State,
    IReadOnlyList<ReactionCommandResult> Commands,
    bool BudgetReached);
