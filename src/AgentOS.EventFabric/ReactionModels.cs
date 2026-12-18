namespace AgentOS.EventFabric;

/// <summary>
/// One compiled AOL reaction (<c>on &lt;EventPattern&gt; [where &lt;guard&gt;] { &lt;statements&gt; }</c>, ADR-0047).
/// Separate reactions are order-independent (AOL §8.3); statements within one reaction keep their
/// original 1-based positions and are issued in order.
/// </summary>
public sealed record CompiledReaction(
    string Id,
    string EventPattern,
    ReactionGuard Guard,
    IReadOnlyList<ReactionStatement> Statements)
{
    /// <summary>Matches an exact event type or a family wildcard such as <c>Budget.*</c> (AOL §8.1).</summary>
    public bool MatchesEvent(string eventType)
    {
        if (string.IsNullOrEmpty(eventType))
        {
            return false;
        }

        if (EventPattern.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = EventPattern[..^1];
            return eventType.StartsWith(prefix, StringComparison.Ordinal) && eventType.Length > prefix.Length;
        }

        return string.Equals(EventPattern, eventType, StringComparison.Ordinal);
    }
}

/// <summary>
/// One runnable command statement inside a reaction. <see cref="Position"/> is its 1-based index
/// in the original reaction body (counting any unbuilt statements too), so enabling a later command
/// never changes an existing statement's idempotency key (AOL §8.3, ADR-0047).
/// </summary>
public sealed record ReactionStatement(int Position, ReactionAction Action);

/// <summary>A command a compiled reaction can submit through admission.</summary>
public abstract record ReactionAction;

/// <summary><c>switch &lt;Agent&gt; to profile &lt;Profile&gt;</c> → <c>SwitchAgentProfile</c>.</summary>
public sealed record SwitchProfileAction(string Agent, string Profile) : ReactionAction;

/// <summary><c>cancel</c> / <c>cancel execution</c> → <c>CancelExecution</c>.</summary>
public sealed record CancelExecutionAction(string Reason) : ReactionAction;
