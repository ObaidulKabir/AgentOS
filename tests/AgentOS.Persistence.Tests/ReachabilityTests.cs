using AgentOS.Persistence;

namespace AgentOS.Persistence.Tests;

/// <summary>The readiness check needs no running database to answer for one that is missing.</summary>
public class ReachabilityTests
{
    [Fact]
    public async Task AnUnreachableDatabaseIsNotReachableAndNothingIsThrown()
    {
        // Port 1 on this machine has no PostgreSQL; the check must answer false, not throw.
        using var store = new PostgresExecutionStore("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x;Timeout=2");

        Assert.False(await store.IsReachableAsync(TimeSpan.FromSeconds(3)));
    }
}
