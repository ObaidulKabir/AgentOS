using AgentOS.Language.Ast;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>Split depths merge to the smallest, and a larger depth widens a smaller one (ADR-0005, ADR-0043).</summary>
public class AutonomyMergeTests
{
    private static AutonomyRule Allow(string action) => new(AutonomyVerdict.Allow, action, null, default);

    [Fact]
    public void ALargerDelegateDepthWidensASmallerOne()
    {
        var widening = AutonomyMerge.FindWideningRules([Allow("delegate depth <= 1")], [Allow("delegate depth <= 2")]).ToArray();

        Assert.Single(widening);
    }

    [Fact]
    public void TwoSplitAllowsMergeToTheSmallerDepth()
    {
        var merged = AutonomyMerge.MergeMostRestrictive([[Allow("split depth <= 3")], [Allow("split depth <= 1")]]);

        Assert.Equal("split depth <= 1", Assert.Single(merged).Action);
    }

    [Fact]
    public void ALargerSplitDepthWidensASmallerOne()
    {
        var widening = AutonomyMerge.FindWideningRules([Allow("split depth <= 1")], [Allow("split depth <= 2")]).ToArray();

        Assert.Equal("split", Assert.Single(widening).ActionKey);
    }

    [Fact]
    public void ASplitAllowWithoutADepthNeverComparesWithOne()
    {
        var merged = AutonomyMerge.MergeMostRestrictive([[Allow("split")], [Allow("split depth <= 1")]]);

        Assert.Equal("split", Assert.Single(merged).Action);
        Assert.Empty(AutonomyMerge.FindWideningRules([Allow("split depth <= 1")], [Allow("split")]));
    }
}
