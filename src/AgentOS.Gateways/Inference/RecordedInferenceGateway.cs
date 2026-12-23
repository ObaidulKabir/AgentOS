namespace AgentOS.Gateways.Inference;

/// <summary>
/// A request for one pinned offering. The offering id is chosen by the caller; this gateway
/// does not select a model (M1: pinned offering, recorded response).
/// </summary>
public sealed record InferenceRequest(string OfferingId, string WorkItemName, string Instruction, string InputText, string IdempotencyKey);

/// <summary><see cref="CostUsd"/> is what the provider reported for the call, or null when it reported none.</summary>
public sealed record InferenceResponse(string OfferingId, string Content, decimal? CostUsd = null, int? InputTokens = null, int? OutputTokens = null);

/// <param name="IsTransportFailure">
/// True for provider 5xx, timeouts and unreachable networks — the only failures that advance a fallback chain (ADR-0048).
/// </param>
public sealed class InferenceException(string message, bool isTransportFailure = false) : Exception(message)
{
    public bool IsTransportFailure { get; } = isTransportFailure;
}

/// <summary>Model calls are network I/O, so the port is asynchronous and cancellable. Implementations must allow concurrent calls.</summary>
public interface IInferenceGateway
{
    Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default);

    /// <summary>One turn in which the model may ask for tools (ADR-0039 amendment). Gateways that cannot do this refuse.</summary>
    Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This gateway does not answer tool turns.");

    /// <summary>
    /// <see cref="CompleteAsync"/>, reporting the model's text to <paramref name="onText"/> in parts as the provider writes it, and
    /// still returning the complete response (ADR-0057, decision 2). Parts are for readers only: the response is what counts. A gateway
    /// that cannot stream keeps this default, which reports the whole text once, when the call completes.
    /// </summary>
    async Task<InferenceResponse> StreamAsync(InferenceRequest request, Action<string> onText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onText);
        var response = await CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content.Length > 0)
        {
            onText(response.Content);
        }

        return response;
    }

    /// <summary>
    /// <see cref="CompleteTurnAsync"/>, reporting the turn's text content in parts (ADR-0057, decision 3: tool-call arguments are not
    /// reported). The default reports the whole text once, when the turn completes.
    /// </summary>
    async Task<TurnResponse> StreamTurnAsync(TurnRequest request, Action<string> onText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onText);
        var response = await CompleteTurnAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content is { Length: > 0 } content)
        {
            onText(content);
        }

        return response;
    }
}

/// <summary>
/// Answers only for offering ids it was given a recording for. Anything else fails before a
/// caller can publish, so a run cannot silently use a different model.
/// </summary>
public sealed class RecordedInferenceGateway : IInferenceGateway
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _recordings;
    private readonly Dictionary<string, InferenceResponse> _byKey = new(StringComparer.Ordinal);
    private int _callCount;
    private InferenceRequest? _lastRequest;

    public RecordedInferenceGateway(IReadOnlyDictionary<string, string> recordings)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        _recordings = new Dictionary<string, string>(recordings, StringComparer.Ordinal);
    }

    /// <summary>
    /// A recording is a text answer. It never asks for a tool, so it answers a turn whether or not tools were offered.
    /// </summary>
    public async Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var answer = await CompleteAsync(
            new InferenceRequest(request.OfferingId, request.WorkItemName, string.Empty, string.Empty, "turn:" + request.WorkItemName),
            cancellationToken).ConfigureAwait(false);
        return new TurnResponse(answer.OfferingId, answer.Content, [], answer.CostUsd);
    }

    /// <summary>Runs after a new response is stored. A throw here leaves the response cached for the same idempotency key.</summary>
    public Action<InferenceRequest>? AfterRecord { get; set; }

    public int CallCount => Volatile.Read(ref _callCount);

    public InferenceRequest? LastRequest
    {
        get
        {
            lock (_gate)
            {
                return _lastRequest;
            }
        }
    }

    public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<InferenceResponse>(cancellationToken);
        }

        InferenceResponse response;
        lock (_gate)
        {
            _lastRequest = request;
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) && _byKey.TryGetValue(request.IdempotencyKey, out var cached))
            {
                return Task.FromResult(cached);
            }

            if (!_recordings.TryGetValue(request.OfferingId, out var content) || string.IsNullOrWhiteSpace(content))
            {
                return Task.FromException<InferenceResponse>(new InferenceException($"No recording for offering '{request.OfferingId}'."));
            }

            _callCount++;
            response = new InferenceResponse(request.OfferingId, content);
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
            {
                _byKey[request.IdempotencyKey] = response;
            }
        }

        try
        {
            AfterRecord?.Invoke(request);
        }
        catch (Exception ex)
        {
            return Task.FromException<InferenceResponse>(ex);
        }

        return Task.FromResult(response);
    }
}
