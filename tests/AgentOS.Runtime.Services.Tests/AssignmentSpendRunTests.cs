using AgentOS.Kernel.State;
using AgentOS.Tests;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>An agent's spend limit in a run, with the in-memory store. The store is the data, so reopening it returns the same one.</summary>
public sealed class AssignmentSpendRunTests : AssignmentSpendScenarios
{
    private readonly InMemoryExecutionStore _store = new();

    protected override IExecutionStore Reopen() => _store;
}
