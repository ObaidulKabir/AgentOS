using AgentOS.Kernel.State;
using AgentOS.Tests;

namespace AgentOS.Kernel.Tests;

/// <summary>The repair rules on the in-memory store.</summary>
public sealed class OutcomeRepairTests : OutcomeRepairScenarios
{
    private readonly InMemoryExecutionStore _store = new();

    protected override IExecutionStore Reopen() => _store;
}
