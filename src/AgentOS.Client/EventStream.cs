using System.Net.ServerSentEvents;
using System.Text.Json;

namespace AgentOS.Client;

/// <summary>One frame read from the SSE stream: an execution event, a live model output part, or a reset (ADR-0057).</summary>
internal sealed record StreamItem(ExecutionEvent? Event = null, ModelOutputPart? Part = null, ModelOutputReset? Reset = null);

/// <summary>One open connection to an execution's event stream. It hands out only whole events: one cut off half-way is never seen.</summary>
internal sealed class EventStream : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpResponseMessage _response;
    private readonly TimeSpan _idleTimeout;
    private readonly CancellationToken _caller;
    private readonly CancellationTokenSource _idle;
    private readonly IAsyncEnumerator<SseItem<string>> _items;

    public EventStream(HttpResponseMessage response, Stream body, TimeSpan idleTimeout, CancellationToken caller)
    {
        _response = response;
        _idleTimeout = idleTimeout;
        _caller = caller;
        _idle = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _items = SseParser.Create(body).EnumerateAsync(_idle.Token).GetAsyncEnumerator(_idle.Token);
    }

    /// <summary>Whether the connection was given up because the server stayed silent, and not because it failed.</summary>
    public bool WentIdle => _idle.IsCancellationRequested && !_caller.IsCancellationRequested;

    /// <summary>The next frame (execution event, live output part, or output reset), or null when the server closed the stream.</summary>
    public async ValueTask<StreamItem?> NextItemAsync()
    {
        // The clock runs only while waiting for the server, not while the caller handles an event.
        _idle.CancelAfter(_idleTimeout);
        if (!await _items.MoveNextAsync().ConfigureAwait(false))
        {
            return null;
        }

        _idle.CancelAfter(Timeout.InfiniteTimeSpan);
        var current = _items.Current;
        try
        {
            return current.EventType switch
            {
                "output" => new StreamItem(Part: JsonSerializer.Deserialize<ModelOutputPart>(current.Data, Json)
                    ?? throw new AgentOsException("The server sent an empty output part.")),
                "output-reset" => new StreamItem(Reset: JsonSerializer.Deserialize<ModelOutputReset>(current.Data, Json)
                    ?? throw new AgentOsException("The server sent an empty output reset.")),
                _ => new StreamItem(Event: JsonSerializer.Deserialize<ExecutionEvent>(current.Data, Json)
                    ?? throw new AgentOsException("The server sent an empty event.")),
            };
        }
        catch (JsonException ex)
        {
            throw new AgentOsException("The server sent an event this client does not understand.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _items.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
        _idle.Dispose();
    }
}
