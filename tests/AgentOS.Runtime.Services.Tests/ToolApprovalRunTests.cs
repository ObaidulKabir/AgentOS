using AgentOS.Kernel.State;
using AgentOS.Tests;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>Approving one tool call with the in-memory store. The store is the data, so reopening it returns the same one.</summary>
public sealed class ToolApprovalRunTests : ToolApprovalScenarios
{
    private readonly InMemoryExecutionStore _store = new();

    protected override IExecutionStore Reopen() => _store;
}
