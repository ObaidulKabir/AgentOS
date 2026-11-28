namespace AgentOS.Abstractions;

/// <summary>
/// Identifiers shared by every Agent OS component (build plan §5). They are plain strings so the
/// kernel, the API and the tests can round-trip them without a generator library. An empty value
/// is not an identifier; the admission envelope stage rejects it.
/// </summary>
public readonly record struct TenantId(string Value)
{
    public bool IsPresent => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? "";
}

/// <summary>The consistency boundary for runtime state (ADR-0003). One execution, one event order.</summary>
public readonly record struct ExecutionId(string Value)
{
    public bool IsPresent => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? "";
}

/// <summary>The logical principal a command is issued as. Instances are not principals (ADR-0001).</summary>
public readonly record struct PrincipalId(string Value)
{
    public bool IsPresent => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? "";
}

public readonly record struct CommandId(string Value)
{
    public bool IsPresent => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? "";
}

public readonly record struct EventId(string Value)
{
    public bool IsPresent => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? "";
}

/// <summary>Groups every command and event caused by one root request (Domain Model §12.3).</summary>
public readonly record struct CorrelationId(string Value)
{
    public bool IsPresent => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value ?? "";
}
