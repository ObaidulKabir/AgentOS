using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>
/// ADR-0011's text round-trip guarantee, tested for real: print(parse(x)) must re-parse cleanly,
/// be a fixed point under a second print (idempotent formatting), and lower to an identical
/// canonical CSM as the original (semantic equivalence).
/// </summary>
public class FormattingRoundTripTests
{
    private static string RepoSample()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol"));
    }

    private static Ast.ModuleFile ParseClean(string source)
    {
        var d = new DiagnosticBag();
        var module = Parser.Parse(source, d);
        Assert.Empty(d.Diagnostics);
        return module;
    }

    private static string CanonicalCsm(string source)
    {
        var d = new DiagnosticBag();
        var module = Parser.Parse(source, d);
        var checker = new Checker(module, d);
        checker.Check();
        Assert.False(d.HasErrors, string.Join("\n", d.Diagnostics));
        return CanonicalJson.Serialize(Lowering.Lower(module, checker.Binder));
    }

    public static IEnumerable<object[]> Sources()
    {
        yield return ["module m\ntype X { a: Int where a >= 1\n b: Int = 42 }"];
        yield return ["module m\ntype Score = Decimal where value in 0.0..1.0"];
        yield return ["module m\nenum E { A, B, C }"];
        yield return ["module m\nartifact A { claims: List<Text> where size(claims) in 3..50 }"];
        yield return ["module m\nartifact A { x: Int where (1 + 2) * 3 > x && !(x == 4) || x in [1, 2] }"];
        yield return ["module m\nartifact A { x: Text where x.startsWith('a\\'b\\n') ? true : false }"];
        yield return ["module m\napplication App { input t: Text = 'x'\n output o: Text = t\n config c: Int = 1\n budget { money <= 10 USD\n tokens >= 5\n warn at 80% } }"];
        yield return ["module m\ncapability A() -> Text { effects none }\ncapability B() -> Text { effects none }\nagent Ag { role 'r' provides A, B }\napplication App { objective O achievement {\n work one = A() by Ag\n work two = B() by Ag after one soft\n } }"];
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Formatted_ReparsesCleanly_IsIdempotent_AndMeansTheSame(string source)
    {
        var once = ModulePrinter.Print(ParseClean(source));
        var twice = ModulePrinter.Print(ParseClean(once));
        Assert.Equal(once, twice);
        Assert.Equal(CanonicalCsm(source), CanonicalCsm(once));
    }

    [Fact]
    public void MarketBriefSample_RoundTrips()
    {
        var source = RepoSample();
        var once = ModulePrinter.Print(ParseClean(source));
        var twice = ModulePrinter.Print(ParseClean(once));
        Assert.Equal(once, twice);
        Assert.Equal(CanonicalCsm(source), CanonicalCsm(once));
    }

    [Fact]
    public void OutputType_AndBudgetOperator_SurviveRoundTrip()
    {
        // Regression: the parser used to discard an output's declared type and a budget limit's
        // comparison operator, so printed output would not even re-parse.
        const string src = "module m\napplication App { output o: Text = 'a'\n budget { tokens >= 5 } }";
        var printed = ModulePrinter.Print(ParseClean(src));
        Assert.Contains("output o: Text", printed);
        Assert.Contains("tokens >= 5", printed);
    }
}
