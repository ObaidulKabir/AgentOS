using AgentOS.Kernel.State;
using AgentOS.Tests;

namespace AgentOS.Kernel.Tests;

/// <summary>The outcome guard on the in-memory store.</summary>
public sealed class OutcomeGuardTests : OutcomeGuardScenarios
{
    private readonly InMemoryExecutionStore _store = new();

    protected override IExecutionStore Reopen() => _store;
}
