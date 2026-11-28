namespace AgentOS.Gateways.Inference;

/// <summary>
/// A request for one pinned offering. The offering id is chosen by the caller; this gateway
/// does not select a model (M1: pinned offering, recorded response).
/// </summary>
public sealed record InferenceRequest(string OfferingId, string WorkItemName, string Instruction, string InputText);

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

    public RecordedInferenceGateway(IReadOnlyDictionary<string, string> recordings)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        _recordings = new Dictionary<string, string>(recordings, StringComparer.Ordinal);
    }

    public int CallCount { get; private set; }

    public InferenceRequest? LastRequest { get; private set; }

    public InferenceResponse Complete(InferenceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CallCount++;
        LastRequest = request;
        if (!_recordings.TryGetValue(request.OfferingId, out var content) || string.IsNullOrWhiteSpace(content))
        {
            throw new InferenceException($"No recording for offering '{request.OfferingId}'.");
        }

        return new InferenceResponse(request.OfferingId, content);
    }
}
