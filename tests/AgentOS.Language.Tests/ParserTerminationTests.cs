using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>
/// The parser finishes on any input, however malformed (AOS-REQ-AOL-PARSER-TERMINATES). Each pass of a
/// brace-delimited loop must consume at least one token when it reports an error; before this was fixed,
/// a budget line such as <c>money = 10 USD</c> or an enum member such as <c>Low = 1</c> made
/// <c>aos check</c> report the same error forever. Every check here runs under a time limit, so a
/// regression fails the test instead of hanging the run.
/// </summary>
public class ParserTerminationTests
{
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(10);

    /// <summary>Does what <c>aos check</c> does (parse, then check), and fails if it does not finish in time.</summary>
    private static DiagnosticBag CheckWithinTimeLimit(string source)
    {
        var diagnostics = new DiagnosticBag();
        var run = Task.Run(() =>
        {
            var module = Parser.Parse(source, diagnostics);
            new Checker(module, diagnostics).Check();
        });
        Assert.True(run.Wait(TimeLimit), $"aos check did not finish within {TimeLimit.TotalSeconds} s on:\n{source}");
        return diagnostics;
    }

    /// <summary>Parses only, and fails if parsing does not finish in time.</summary>
    private static ModuleFile ParseWithinTimeLimit(string source, out DiagnosticBag diagnostics)
    {
        var bag = new DiagnosticBag();
        var run = Task.Run(() => Parser.Parse(source, bag));
        Assert.True(run.Wait(TimeLimit), $"The parser did not finish within {TimeLimit.TotalSeconds} s on:\n{source}");
        diagnostics = bag;
        return run.Result;
    }

    private static string Budget(string line) => $$"""
        module ref.errors

        application Briefing {
          budget { {{line}} }
        }
        """;

    private static List<Diagnostic> Errors(DiagnosticBag diagnostics) =>
        diagnostics.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    // ----- AC-1: a budget dimension followed by something other than <= or >= -----

    [Theory]
    [InlineData("money = 10 USD")]
    [InlineData("money 10 USD")]
    [InlineData("money < 10 USD")]
    [InlineData("money > 10 USD")]
    [InlineData("money == 10 USD")]
    public void Budget_DimensionWithoutBound_FinishesAndReportsAol2010Once(string line)
    {
        var errors = Errors(CheckWithinTimeLimit(Budget(line)));

        Assert.NotEmpty(errors);
        Assert.Equal("AOL2010", errors[0].Code);
        Assert.Equal("Expected '<=' or '>=' after a budget dimension", errors[0].Message);
        Assert.Single(errors, e => e.Code == "AOL2010");
    }

    [Fact]
    public void Budget_TheReferenceExample_FinishesAndReportsOnlyAol2010()
    {
        var errors = Errors(CheckWithinTimeLimit("""
            module ref.errors

            application Briefing {
              budget { money = 10 USD }
            }
            """));

        var error = Assert.Single(errors);
        Assert.Equal("AOL2010", error.Code);
    }

    // ----- AC-2: the line after a bad one is still read -----

    [Fact]
    public void Budget_GoodLineAfterABadOne_IsStillRead()
    {
        var module = ParseWithinTimeLimit("""
            module ref.errors

            application Briefing {
              budget {
                money = 10 USD
                modelCalls <= 4
              }
            }
            """, out var d);

        var error = Assert.Single(d.Diagnostics);
        Assert.Equal("AOL2010", error.Code);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        var limit = Assert.Single(app.Budget!.Limits);
        Assert.Equal("modelCalls", limit.Dimension);
        Assert.True(limit.IsUpperBound);
    }

    [Fact]
    public void Budget_GoodLimitLaterOnTheSameLine_IsStillRead()
    {
        var module = ParseWithinTimeLimit(Budget("money = 10 USD modelCalls <= 4"), out var d);

        Assert.Equal("AOL2010", Assert.Single(d.Diagnostics).Code);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        Assert.Equal("modelCalls", Assert.Single(app.Budget!.Limits).Dimension);
    }

    [Fact]
    public void Budget_WarnAfterABadLine_IsStillRead()
    {
        var module = ParseWithinTimeLimit("""
            module ref.errors

            application Briefing {
              budget {
                money = 10 USD
                warn at 80%
              }
            }
            """, out var d);

        Assert.Equal("AOL2010", Assert.Single(d.Diagnostics).Code);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        Assert.NotNull(app.Budget!.WarnAt);
    }

    [Fact]
    public void Budget_DimensionAloneOnItsLine_StillReportsAol2010AndReadsTheNextLine()
    {
        // The AOL reference's original AOL2010 example: it finished before the fix too, and must not change.
        var module = ParseWithinTimeLimit("""
            module ref.errors

            application Briefing {
              budget {
                money
                modelCalls <= 4
              }
            }
            """, out var d);

        Assert.Equal("AOL2010", Assert.Single(d.Diagnostics).Code);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        Assert.Equal("modelCalls", Assert.Single(app.Budget!.Limits).Dimension);
    }

    // ----- AC-3: a budget line or an enum member that does not start with a name -----

    [Theory]
    [InlineData("10 USD")]
    [InlineData("<= 10 USD")]
    [InlineData("= 10 USD")]
    [InlineData("\"money\" <= 10 USD")]
    public void Budget_LineNotStartingWithAName_FinishesAndReportsAol2001(string line)
    {
        var errors = Errors(CheckWithinTimeLimit(Budget(line)));

        Assert.NotEmpty(errors);
        Assert.Equal("AOL2001", errors[0].Code);
        Assert.StartsWith("Expected Identifier as a budget dimension, found ", errors[0].Message);
    }

    [Theory]
    [InlineData("enum Region { EU; UK }")]
    [InlineData("enum Level { Low = 1 }")]
    [InlineData("enum Level { Low = 1, High = 2 }")]
    [InlineData("enum Level { 1 }")]
    [InlineData("enum Level { \"Low\" }")]
    public void Enum_MemberThatIsNotAName_FinishesAndReportsAol2001(string declaration)
    {
        var errors = Errors(CheckWithinTimeLimit("module ref.errors\n\n" + declaration + "\n"));

        Assert.NotEmpty(errors);
        Assert.Equal("AOL2001", errors[0].Code);
        Assert.StartsWith("Expected Identifier as enum member, found ", errors[0].Message);
    }

    [Fact]
    public void Enum_BadTokenBetweenMembers_KeepsTheMembersAroundIt()
    {
        var module = ParseWithinTimeLimit("module m\nenum Region { EU; UK; US }\n", out var d);

        Assert.All(d.Diagnostics, e => Assert.Equal("AOL2001", e.Code));
        Assert.Equal(2, d.Diagnostics.Count);
        var region = Assert.IsType<EnumDecl>(module.Declarations[0]);
        Assert.Equal(["EU", "UK", "US"], region.Members);
    }

    // ----- AC-4: every brace-delimited block finishes on a bad token -----

    /// <summary>Every block the parser reads with a "until '}' or end of file" loop; X marks where the bad token goes.</summary>
    private static readonly (string Block, string Source)[] Blocks =
    [
        ("enum", "enum E { X A }"),
        ("union", "union U { X A }"),
        ("capability", "capability C(x: Text) -> Text { X }"),
        ("trait", "trait T { X }"),
        ("agent", "agent A { X }"),
        ("profile", "agent A { profile P { X } }"),
        ("model", "agent A { model { X } }"),
        ("autonomy", "agent A { autonomy { X } }"),
        ("application", "application App { X }"),
        ("policy", "application App { policy P { X } }"),
        ("reaction", "application App { on Budget.SoftThresholdReached { X } }"),
        ("budget", "application App { budget { X } }"),
        ("budget dimension", "application App { budget { money X } }"),
        ("space", "application App { space S directed { X } }"),
        ("objective", "application App { objective O achievement { X } }"),
        ("contract", "contract C for Text { X }"),
        ("remediate", "contract C for Text { remediate { X } }"),
        ("judged-by-model", "evaluator E(x: Text) -> Score judged by model { X }"),
        ("test", "test \"t\" { X }"),
    ];

    private static readonly string[] BadTokens = ["=", "10", "<", ";", ",", ")", "]", "\"text\"", "money = 10 USD"];

    public static TheoryData<string, string> BlockAndBadToken()
    {
        var data = new TheoryData<string, string>();
        foreach (var (block, _) in Blocks)
        foreach (var token in BadTokens)
        {
            // ';' separates remediation steps, so it is legal in a remediate block.
            if (block == "remediate" && token == ";") continue;
            data.Add(block, token);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(BlockAndBadToken))]
    public void EveryBlock_WithABadToken_FinishesAndReportsAnError(string block, string badToken)
    {
        var source = "module ref.errors\n\n" + Blocks.Single(b => b.Block == block).Source.Replace("X", badToken) + "\n";

        var diagnostics = CheckWithinTimeLimit(source);

        Assert.True(diagnostics.HasErrors, $"Expected an error for '{badToken}' in a {block} block:\n{source}");
    }
}
