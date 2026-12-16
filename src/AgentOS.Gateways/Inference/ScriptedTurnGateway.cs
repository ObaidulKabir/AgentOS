namespace AgentOS.Gateways.Inference;

/// <summary>
/// Answers from a script, per work item, in order: a tool turn for a tool step, and a plain answer for a step without
/// tools. Keeps every turn request it was sent. Used where a run must not reach a provider (recorded local runs and tests).
/// A script entry that asks for tools cannot answer a plain call, and is refused there.
/// </summary>
public sealed class ScriptedTurnGateway : IInferenceGateway
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<TurnResponse>> _turns;
    private readonly List<TurnRequest> _requests = [];

    public ScriptedTurnGateway(IReadOnlyDictionary<string, IEnumerable<TurnResponse>> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        _turns = turns.ToDictionary(pair => pair.Key, pair => new Queue<TurnResponse>(pair.Value), StringComparer.Ordinal);
    }

    /// <summary>Every turn request received, in order.</summary>
    public IReadOnlyList<TurnRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var turn = Next(request.WorkItemName, request.OfferingId);
        if (turn.ToolCalls.Count > 0 || turn.Content is null)
        {
            throw new InferenceException($"The script for '{request.WorkItemName}' asks for tools where a plain answer is expected.");
        }

        return Task.FromResult(new InferenceResponse(request.OfferingId, turn.Content, turn.CostUsd));
    }

    public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            _requests.Add(request);
        }

        return Task.FromResult(Next(request.WorkItemName, request.OfferingId));
    }

    private TurnResponse Next(string workItemName, string offeringId)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(workItemName, out var queue) || queue.Count == 0)
            {
                throw new InferenceException($"No scripted answer is left for work item '{workItemName}'.");
            }

            return queue.Dequeue() with { OfferingId = offeringId };
        }
    }
}
