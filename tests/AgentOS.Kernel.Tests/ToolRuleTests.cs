using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Tests;

namespace AgentOS.Kernel.Tests;

/// <summary>The rules for one tool on the in-memory store.</summary>
public sealed class ToolRuleTests : ToolRuleScenarios
{
    private readonly InMemoryExecutionStore _store = new();

    protected override IExecutionStore Reopen() => _store;

    /// <summary>A delegatee must not reach a tool its delegator may not call, however either rule is written (ADR-0051, rule 3).</summary>
    [Theory]
    [InlineData("tools", "tools", false)]
    [InlineData("tools", "Refund", false)]
    [InlineData("Refund", "tools", true)]
    [InlineData("Refund", "Search", true)]
    [InlineData("tools;!Refund", "tools", true)]
    [InlineData("tools;!Refund", "tools;!Refund", false)]
    [InlineData("tools;!Refund", "Refund", true)]
    [InlineData("tools;!Refund", "Search", false)]
    [InlineData("tools;?Refund", "tools", true)]
    public void ADelegateeIsComparedToolByTool(string delegator, string delegatee, bool widens)
    {
        var (writer, editor) = (new PrincipalId("Writer"), new PrincipalId("Editor"));
        var catalog = new AdmissionCatalog([], [], [.. Rules(writer, delegator), .. Rules(editor, delegatee)]);

        Assert.Equal(widens, catalog.WidensAuthority(new TenantId("acme"), writer, editor, DateTimeOffset.UtcNow));

        static IEnumerable<AutonomyConstraint> Rules(PrincipalId agent, string rules) => rules.Split(';').Select(rule => new AutonomyConstraint(
            agent,
            rule == "tools" ? AdmissionActions.CapabilityInvoke : AdmissionActions.InvokeTool(rule.TrimStart('!', '?')),
            rule[0] switch { '!' => AutonomyVerdict.Deny, '?' => AutonomyVerdict.RequireApproval, _ => AutonomyVerdict.Allow }));
    }
}
