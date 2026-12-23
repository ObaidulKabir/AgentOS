using System.Threading.Channels;
using AgentOS.Abstractions;

namespace AgentOS.Agent;

/// <summary>
/// One attempt of one model call, as readers see it (ADR-0057). <see cref="CallKey"/> is the call's journal key; a retried call keeps
/// its key and counts up <see cref="Attempt"/>, so a reader knows to start that call's text again.
/// </summary>
public sealed record ModelCallRef(ExecutionId ExecutionId, string WorkItemName, string CallKey, int Attempt);

/// <summary>What a reader is sent about a model call's text. Nothing here is journaled or used as state (ADR-0057, decision 1).</summary>
public abstract record ModelOutput(ModelCallRef Call);

/// <summary>
/// Text the model wrote. <see cref="Offset"/> is where it starts in the call's text, counted in characters, so a reader can append it
/// and notice a gap. A reader who joins mid-answer first gets one part at offset 0 with the text so far.
/// </summary>
public sealed record ModelOutputPart(ModelCallRef Call, int Offset, string Text) : ModelOutput(Call);

/// <summary>The attempt broke: drop its text. The call then fails, retries or falls back as it would without streaming (decision 6).</summary>
public sealed record ModelOutputReset(ModelCallRef Call) : ModelOutput(Call);

/// <summary>The attempt finished writing. Its complete answer is the one journaled, which readers get from the execution's events.</summary>
public sealed record ModelOutputEnded(ModelCallRef Call) : ModelOutput(Call);

/// <summary>A reader's view of one execution's model output, live, until disposed.</summary>
public interface IModelOutputSubscription : IDisposable
{
    ChannelReader<ModelOutput> Reader { get; }
}

/// <summary>
/// The port the agent loop hands model text to, and readers subscribe to by execution (ADR-0057, decision 4). Publishing never blocks
/// and never fails the step: a reader that cannot keep up loses parts, never the answer, and delivery is at most once (decision 9).
/// </summary>
public interface IModelOutputRelay
{
    void Publish(ModelOutput output);

    IModelOutputSubscription Subscribe(ExecutionId executionId);
}

/// <summary>
/// The relay inside one host (ADR-0057, decision 4). It keeps the text written so far for each open attempt, so a reader who subscribes
/// mid-answer catches up, and frees it when the attempt ends or is reset. Readers on another host see no parts until a relay between
/// hosts is built behind the same port.
/// </summary>
public sealed class InHostModelOutputRelay : IModelOutputRelay
{
    /// <summary>The most text kept for one open attempt. Past it, parts still go to readers, but a late reader no longer catches up.</summary>
    public const int MaxKeptChars = 1_000_000;

    /// <summary>The most outputs waiting for one slow reader. Past it the oldest are dropped, which the reader sees as a gap in offsets.</summary>
    public const int MaxQueuedPerReader = 1_024;

    private readonly object _gate = new();
    private readonly Dictionary<(ExecutionId Execution, string WorkItem, string CallKey), Open> _open = [];
    private readonly Dictionary<ExecutionId, List<Subscription>> _readers = [];

    public void Publish(ModelOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        lock (_gate)
        {
            var key = (output.Call.ExecutionId, output.Call.WorkItemName, output.Call.CallKey);
            switch (output)
            {
                case ModelOutputPart part:
                    if (!_open.TryGetValue(key, out var open) || open.Attempt != part.Call.Attempt)
                    {
                        open = new Open(part.Call.Attempt);
                        _open[key] = open;
                    }

                    if (open.Kept && open.Text.Length == part.Offset && open.Text.Length + part.Text.Length <= MaxKeptChars)
                    {
                        open.Text.Append(part.Text);
                    }
                    else
                    {
                        open.Kept = false;
                    }

                    break;
                case ModelOutputReset or ModelOutputEnded:
                    _open.Remove(key);
                    break;
            }

            if (_readers.TryGetValue(output.Call.ExecutionId, out var readers))
            {
                foreach (var reader in readers)
                {
                    reader.Channel.Writer.TryWrite(output);
                }
            }
        }
    }

    public IModelOutputSubscription Subscribe(ExecutionId executionId)
    {
        lock (_gate)
        {
            var subscription = new Subscription(this, executionId);
            // The catch-up and the registration happen under one lock, so no part falls between them.
            foreach (var ((execution, workItem, callKey), open) in _open)
            {
                if (execution == executionId && open.Kept && open.Text.Length > 0)
                {
                    subscription.Channel.Writer.TryWrite(new ModelOutputPart(new ModelCallRef(execution, workItem, callKey, open.Attempt), 0, open.Text.ToString()));
                }
            }

            if (!_readers.TryGetValue(executionId, out var readers))
            {
                readers = [];
                _readers[executionId] = readers;
            }

            readers.Add(subscription);
            return subscription;
        }
    }

    /// <summary>The number of attempts whose text is kept now. For tests: it shows that ended attempts are freed.</summary>
    public int OpenAttempts
    {
        get
        {
            lock (_gate)
            {
                return _open.Count;
            }
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            if (_readers.TryGetValue(subscription.ExecutionId, out var readers) && readers.Remove(subscription) && readers.Count == 0)
            {
                _readers.Remove(subscription.ExecutionId);
            }
        }

        subscription.Channel.Writer.TryComplete();
    }

    private sealed class Open(int attempt)
    {
        public int Attempt { get; } = attempt;

        public System.Text.StringBuilder Text { get; } = new();

        public bool Kept { get; set; } = true;
    }

    private sealed class Subscription(InHostModelOutputRelay relay, ExecutionId executionId) : IModelOutputSubscription
    {
        private int _disposed;

        public ExecutionId ExecutionId { get; } = executionId;

        public Channel<ModelOutput> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<ModelOutput>(
            new BoundedChannelOptions(MaxQueuedPerReader) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public ChannelReader<ModelOutput> Reader => Channel.Reader;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                relay.Remove(this);
            }
        }
    }
}

/// <summary>
/// Gathers one attempt's text from the gateway and sends it to the relay in batches (ADR-0057, decision 5): when
/// <see cref="BatchInterval"/> has passed since the last send, or the gathered text reaches <see cref="MaxBatchChars"/>, and at the end.
/// Disposing it without <see cref="Finish"/> sends a reset, so a broken or cancelled attempt never leaves readers with partial text.
/// </summary>
public sealed class ModelOutputBatcher : IDisposable
{
    public static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(100);
    public const int MaxBatchChars = 2_000;

    private readonly IModelOutputRelay _relay;
    private readonly ModelCallRef _call;
    private readonly TimeProvider _clock;
    private readonly System.Text.StringBuilder _pending = new();
    private readonly object _gate = new();
    private long _lastSent;
    private int _offset;
    private bool _done;

    public ModelOutputBatcher(IModelOutputRelay relay, ModelCallRef call, TimeProvider? clock = null)
    {
        _relay = relay ?? throw new ArgumentNullException(nameof(relay));
        _call = call ?? throw new ArgumentNullException(nameof(call));
        _clock = clock ?? TimeProvider.System;
        _lastSent = _clock.GetTimestamp();
    }

    /// <summary>Text from the gateway. Safe to call from the gateway's own thread.</summary>
    public void Add(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_gate)
        {
            if (_done)
            {
                return;
            }

            _pending.Append(text);
            if (_pending.Length >= MaxBatchChars || _clock.GetElapsedTime(_lastSent) >= BatchInterval)
            {
                SendPending();
            }
        }
    }

    /// <summary>The attempt finished: send what is left, then say it ended.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            if (_done)
            {
                return;
            }

            SendPending();
            _done = true;
            Send(new ModelOutputEnded(_call));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_done)
            {
                return;
            }

            _done = true;
            _pending.Clear();
            Send(new ModelOutputReset(_call));
        }
    }

    private void SendPending()
    {
        if (_pending.Length > 0)
        {
            var text = _pending.ToString();
            _pending.Clear();
            Send(new ModelOutputPart(_call, _offset, text));
            _offset += text.Length;
        }

        _lastSent = _clock.GetTimestamp();
    }

    private void Send(ModelOutput output)
    {
        try
        {
            _relay.Publish(output);
        }
        catch (Exception)
        {
            // Readers are a preview; a relay that fails must never fail the model call (ADR-0057, decision 9).
        }
    }
}
