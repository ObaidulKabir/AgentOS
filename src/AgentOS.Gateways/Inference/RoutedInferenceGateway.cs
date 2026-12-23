namespace AgentOS.Gateways.Inference;

/// <summary>
/// Sends each model call to the adapter that owns its offering (ADR-0049). An offering with no
/// route is refused before anything is sent, matching a missing connection on a single adapter.
/// </summary>
public sealed class RoutedInferenceGateway : IInferenceGateway
{
    private readonly Dictionary<string, IInferenceGateway> _byOffering;

    public RoutedInferenceGateway(IReadOnlyDictionary<string, IInferenceGateway> byOffering)
    {
        ArgumentNullException.ThrowIfNull(byOffering);
        _byOffering = new Dictionary<string, IInferenceGateway>(byOffering, StringComparer.Ordinal);
    }

    /// <summary>
    /// Builds one gateway that covers every offering in <paramref name="connections"/>, splitting
    /// OpenAI-compatible and Anthropic Messages offerings onto their adapters and sharing
    /// <paramref name="http"/>.
    /// </summary>
    public static IInferenceGateway ForConnections(IReadOnlyDictionary<string, ProviderConnection> connections, HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(http);

        var openAi = new Dictionary<string, ProviderConnection>(StringComparer.Ordinal);
        var anthropic = new Dictionary<string, ProviderConnection>(StringComparer.Ordinal);
        foreach (var (id, connection) in connections)
        {
            switch (connection.Adapter)
            {
                case InferenceAdapterKind.OpenAiCompatible:
                    openAi[id] = connection;
                    break;
                case InferenceAdapterKind.AnthropicMessages:
                    anthropic[id] = connection;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(connections), connection.Adapter, $"Unknown adapter for offering '{id}'.");
            }
        }

        var routes = new Dictionary<string, IInferenceGateway>(StringComparer.Ordinal);
        if (openAi.Count > 0)
        {
            var gateway = new OpenAiCompatibleInferenceGateway(openAi, http);
            foreach (var id in openAi.Keys)
            {
                routes[id] = gateway;
            }
        }

        if (anthropic.Count > 0)
        {
            var gateway = new AnthropicMessagesInferenceGateway(anthropic, http);
            foreach (var id in anthropic.Keys)
            {
                routes[id] = gateway;
            }
        }

        return new RoutedInferenceGateway(routes);
    }

    public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return For(request.OfferingId).CompleteAsync(request, cancellationToken);
    }

    public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return For(request.OfferingId).CompleteTurnAsync(request, cancellationToken);
    }

    /// <summary>Streams through the adapter that owns the offering, so an adapter that streams is not reduced to the default.</summary>
    public Task<InferenceResponse> StreamAsync(InferenceRequest request, Action<string> onText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return For(request.OfferingId).StreamAsync(request, onText, cancellationToken);
    }

    public Task<TurnResponse> StreamTurnAsync(TurnRequest request, Action<string> onText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return For(request.OfferingId).StreamTurnAsync(request, onText, cancellationToken);
    }

    private IInferenceGateway For(string offeringId) =>
        _byOffering.TryGetValue(offeringId, out var gateway)
            ? gateway
            : throw new InferenceException($"No provider connection for offering '{offeringId}'.");
}
