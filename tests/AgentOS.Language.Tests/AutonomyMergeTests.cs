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

    [Fact]
    public void TheSmallestAssignmentCapSurvivesCompositionAndAProfileCannotWidenIt()
    {
        var loose = Allow("spend <= 5 USD per assignment");
        var tight = Allow("spend <= 1.25 USD per assignment");
        Assert.Equal(tight, Assert.Single(AutonomyMerge.MergeMostRestrictive([[loose], [tight]])));
        Assert.Equal(tight, Assert.Single(AutonomyMerge.MergeMostRestrictive([[tight], [loose]])));
        Assert.Equal(loose, Assert.Single(AutonomyMerge.FindWideningRules([tight], [loose])).WideningRule);
    }

    [Fact]
    public void AnUnreadableAssignmentCapIsNotDroppedInComposition()
    {
        var valid = Allow("spend <= 5 USD per assignment");
        var invalid = Allow("spend <= 3 EUR per assignment");
        Assert.Equal(invalid, Assert.Single(AutonomyMerge.MergeMostRestrictive([[valid], [invalid]])));
        Assert.Equal(invalid, Assert.Single(AutonomyMerge.MergeMostRestrictive([[invalid], [valid]])));
    }

    [Fact]
    public void TheSoonestExplicitDeadlineForTheSameRoleSurvivesComposition()
    {
        var plain = Allow("ask by role editor");
        var shorter = Allow("ask by role editor within 30m");
        var longer = Allow("ask by role editor within 2 h");
        Assert.Equal(shorter, Assert.Single(AutonomyMerge.MergeMostRestrictive([[plain, longer], [shorter]])));
        Assert.Equal(shorter, Assert.Single(AutonomyMerge.MergeMostRestrictive([[shorter], [plain, longer]])));
        Assert.Equal(longer, Assert.Single(AutonomyMerge.FindWideningRules([shorter], [longer])).WideningRule);
    }
}
