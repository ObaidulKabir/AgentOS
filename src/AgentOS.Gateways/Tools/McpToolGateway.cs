using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentOS.Gateways.Tools;

/// <summary>
/// One tool on an MCP server (ADR-0040). The endpoint is the server's Streamable HTTP address; <see cref="ServerToolName"/>
/// is the tool's name on that server. The endpoint is the only host the gateway calls for this tool.
/// </summary>
public sealed record McpToolBinding
{
    public McpToolBinding(string capability, string effectClass, Uri endpoint, string serverToolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverToolName);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!EffectClasses.All.Contains(effectClass))
        {
            throw new ArgumentException($"'{effectClass}' is not an effect class: one of {string.Join(", ", EffectClasses.All)}.", nameof(effectClass));
        }

        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback)))
        {
            throw new ArgumentException("An MCP server's address must use https, or http on this machine only.", nameof(endpoint));
        }

        Capability = capability;
        EffectClass = effectClass;
        Endpoint = endpoint;
        ServerToolName = serverToolName;
    }

    public string Capability { get; }

    public string EffectClass { get; }

    public Uri Endpoint { get; }

    public string ServerToolName { get; }
}

/// <summary>
/// Calls tools on MCP servers over Streamable HTTP (ADR-0040). One session is opened per server on first use and kept for the
/// run, so a resumed run does not repeat the handshake for every call. A failure before a call is sent is a refusal, because
/// nothing reached the server. A failure after it is sent is an unknown outcome, which the loop treats by the tool's effect.
/// </summary>
public sealed class McpToolGateway(IReadOnlyDictionary<string, McpToolBinding> bindings, HttpClient http, IReadOnlyDictionary<string, string>? apiKeys = null)
    : IToolGateway, IAsyncDisposable
{
    private readonly Dictionary<string, McpToolBinding> _bindings = new(bindings, StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keys = new(apiKeys ?? new Dictionary<string, string>(), StringComparer.Ordinal);
    // A session carries the key it was opened with, so sessions are keyed by server and key together (ADR-0040).
    private readonly Dictionary<(string Endpoint, string? Key), McpClient> _sessions = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ToolCallOutcome> InvokeAsync(
        string capability, string idempotencyKey, IReadOnlyDictionary<string, JsonNode?> arguments, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!_bindings.TryGetValue(capability, out var binding))
        {
            throw new ToolRefusedException($"no MCP tool is bound to capability '{capability}'");
        }

        var session = await SessionAsync(binding, cancellationToken).ConfigureAwait(false);
        var values = arguments.ToDictionary(pair => pair.Key, pair => (object?)(pair.Value is null ? null : JsonSerializer.SerializeToElement(pair.Value)), StringComparer.Ordinal);
        try
        {
            var result = await session.CallToolAsync(binding.ServerToolName, values, cancellationToken: cancellationToken).ConfigureAwait(false);
            var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            return new ToolCallOutcome(result.IsError == true ? 500 : 200, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ToolOutcomeUnknownException($"the MCP tool '{capability}' was sent but gave no answer: {ex.Message}", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var session in _sessions.Values)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            _sessions.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<McpClient> SessionAsync(McpToolBinding binding, CancellationToken cancellationToken)
    {
        var session = (Endpoint: binding.Endpoint.AbsoluteUri, Key: _keys.GetValueOrDefault(binding.Capability));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sessions.TryGetValue(session, out var open))
            {
                return open;
            }

            var options = new HttpClientTransportOptions { Endpoint = binding.Endpoint, Name = binding.Capability };
            if (_keys.TryGetValue(binding.Capability, out var key))
            {
                options.AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + key };
            }

            try
            {
                var transport = new HttpClientTransport(options, http, loggerFactory: null, ownsHttpClient: false);
                var client = await McpClient.CreateAsync(transport, null, null, cancellationToken).ConfigureAwait(false);
                _sessions[session] = client;
                return client;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The handshake failed before any tool call was sent, so nothing reached the tool.
                throw new ToolRefusedException($"the MCP server for '{binding.Capability}' could not be opened: {ex.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
