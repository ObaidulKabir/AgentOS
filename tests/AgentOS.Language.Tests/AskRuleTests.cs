using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>The AOL verb 'ask' names who may answer (ADR-0056, decision 8 and question 4; DevWeave AOS-REQ-ASK-A-PERSON AC-4).</summary>
public class AskRuleTests
{
    private static DiagnosticBag Check(string autonomy, string where = "agent")
    {
        var source = where == "agent"
            ? $$"""
                module m
                agent A {
                  role "x"
                  autonomy { {{autonomy}} }
                }
                """
            : $$"""
                module m
                trait Careful { autonomy { {{autonomy}} } }
                """;
        var d = new DiagnosticBag();
        var module = Parser.Parse(source, d);
        Assert.Empty(d.Diagnostics);
        new Checker(module, d).Check();
        return d;
    }

    [Theory]
    [InlineData("allow ask by role developer")]
    [InlineData("deny ask")]
    [InlineData("require approval ask")]
    [InlineData("require approval ask by role lead")]
    public void AnAskRuleThatNamesWhoAnswersOrNeedsNoOneIsAccepted(string rule) =>
        Assert.DoesNotContain(Check(rule).Diagnostics, x => x.Code == "AOL3032");

    [Theory]
    [InlineData("allow ask", "'allow ask' of agent 'A'")]
    [InlineData("allow ask by developer", "'allow ask by developer' of agent 'A'")]
    [InlineData("allow ask by role", "'allow ask by role' of agent 'A'")]
    [InlineData("deny ask everyone", "'deny ask everyone' of agent 'A'")]
    public void AnAllowAskWithoutARoleIsRefusedNamingTheRule(string rule, string named)
    {
        var error = Assert.Single(Check(rule).Diagnostics, x => x.Code == "AOL3032");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains(named, error.Message);
    }

    [Fact]
    public void ATraitIsCheckedToo()
    {
        var error = Assert.Single(Check("allow ask", where: "trait").Diagnostics, x => x.Code == "AOL3032");
        Assert.Contains("of trait 'Careful'", error.Message);
    }
}
