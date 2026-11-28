namespace AgentOS.Gateways.Inference;

/// <summary>
/// A request for one pinned offering. The offering id is chosen by the caller; this gateway
/// does not select a model (M1: pinned offering, recorded response).
/// </summary>
public sealed record InferenceRequest(string OfferingId, string WorkItemName, string Instruction, string InputText, string IdempotencyKey);

public sealed record InferenceResponse(string OfferingId, string Content);

public sealed class InferenceException(string message) : Exception(message);

public interface IInferenceGateway
{
    InferenceResponse Complete(InferenceRequest request);
}

/// <summary>
/// Answers only for offering ids it was given a recording for. Anything else fails before a
/// caller can publish, so a run cannot silently use a different model.
/// </summary>
public sealed class RecordedInferenceGateway : IInferenceGateway
{
    private readonly Dictionary<string, string> _recordings;
    private readonly Dictionary<string, InferenceResponse> _byKey = new(StringComparer.Ordinal);

    public RecordedInferenceGateway(IReadOnlyDictionary<string, string> recordings)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        _recordings = new Dictionary<string, string>(recordings, StringComparer.Ordinal);
    }

    /// <summary>Runs after a new response is stored. A throw here leaves the response cached for the same idempotency key.</summary>
    public Action<InferenceRequest>? AfterRecord { get; set; }

    public int CallCount { get; private set; }

    public InferenceRequest? LastRequest { get; private set; }

    public InferenceResponse Complete(InferenceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        LastRequest = request;
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) && _byKey.TryGetValue(request.IdempotencyKey, out var cached))
        {
            return cached;
        }

        if (!_recordings.TryGetValue(request.OfferingId, out var content) || string.IsNullOrWhiteSpace(content))
        {
            throw new InferenceException($"No recording for offering '{request.OfferingId}'.");
        }

        CallCount++;
        var response = new InferenceResponse(request.OfferingId, content);
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            _byKey[request.IdempotencyKey] = response;
        }

        AfterRecord?.Invoke(request);
        return response;
    }
}
