using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class CheckerTests
{
    private static Checker CheckSource(string source, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        Assert.Empty(diagnostics.Diagnostics); // fixtures below must parse cleanly before we check them
        var checker = new Checker(module, diagnostics);
        checker.Check();
        return checker;
    }

    [Fact]
    public void MarketBrief_Subset_ChecksCleanly()
    {
        // The full reduced Market Brief fixture: types, an artifact, two capabilities, two
        // agents, and an application with a two-step objective whose dependency is inferred
        // from gather.output, exactly as AOL §2 and §4.6 describe.
        CheckSource(""""
            module acme.research.brief

            type Claim {
              statement: Text
              sources: List<Url> where size(sources) >= 1
            }

            artifact ResearchFindings {
              topic: Text
              claims: List<Claim> where size(claims) in 3..50
            }

            artifact Brief {
              title: Text
            }

            capability GatherFindings(topic: Text) -> ResearchFindings {
              effects read.external
            }

            capability ComposeBrief(findings: ResearchFindings) -> Brief {
              effects none
            }

            agent Researcher {
              role "Researches a topic."
              provides GatherFindings
            }

            agent Writer {
              role "Writes a brief."
              provides ComposeBrief
            }

            application MarketBrief {
              input topic: Text

              objective ProduceBrief achievement {
                work gather = GatherFindings(topic) by Researcher
                work compose = ComposeBrief(gather.output) by Writer
                outcome brief = compose.output
              }
            }
            """", out var d);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void UnresolvedFieldType_ReportsDiagnostic()
    {
        CheckSource("module m\ntype X { a: NoSuchType }", out var d);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3001");
    }

    [Fact]
    public void DuplicateDeclarationName_ReportsDiagnostic()
    {
        CheckSource("module m\ntype X { a: Int }\ntype X { b: Int }", out var d);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3002");
    }

    [Fact]
    public void WorkItem_CallingUndeclaredCapability_ReportsDiagnostic()
    {
        CheckSource("""
            module m
            agent A { role "x" }
            application App {
              objective O achievement {
                work w = NoSuchCapability() by A
              }
            }
            """, out var d);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3003");
    }

    [Fact]
    public void AgentProvides_UndeclaredCapability_ReportsDiagnostic()
    {
        CheckSource("module m\nagent A { role \"x\" provides NoSuchCapability }", out var d);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3004");
    }

    [Fact]
    public void DependencyCycle_BetweenTwoWorkItems_IsDetected()
    {
        // compose depends on gather via gather.output AND gather is forced to depend on
        // compose via an explicit 'after' — a direct, unambiguous two-node cycle.
        var checker = CheckSource("""
            module m
            capability A(x: Text) -> Text { effects none }
            agent Ag { role "x" provides A }
            application App {
              objective O achievement {
                work gather = A(compose.output) by Ag
                work compose = A(gather.output) by Ag after gather
              }
            }
            """, out var d);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3005");
    }

    [Fact]
    public void LinearDependencyChain_IsNotFlaggedAsACycle()
    {
        CheckSource("""
            module m
            capability A(x: Text) -> Text { effects none }
            agent Ag { role "x" provides A }
            application App {
              objective O achievement {
                work one = A(App.topic) by Ag
                work two = A(one.output) by Ag
                work three = A(two.output) by Ag
              }
              input topic: Text
            }
            """, out var d);
        Assert.DoesNotContain(d.Diagnostics, x => x.Code == "AOL3005");
    }

    [Fact]
    public void AfterReferencingUnknownWorkItem_ReportsDiagnostic()
    {
        CheckSource("""
            module m
            capability A(x: Text) -> Text { effects none }
            agent Ag { role "x" provides A }
            application App {
              objective O achievement {
                work one = A(topic) by Ag after noSuchWork
              }
              input topic: Text
            }
            """, out var d);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3009");
    }

    [Fact]
    public void AssigneeNotADeclaredAgent_IsOnlyAWarning()
    {
        // "by SomeRole" is valid per AOL §4.6 ("by names an agent, a role, or any");
        // roles aren't resolved yet, so this must not be a hard error.
        var checker = CheckSource("""
            module m
            capability A(x: Text) -> Text { effects none }
            application App {
              objective O achievement {
                work one = A(topic) by SomeRole
              }
              input topic: Text
            }
            """, out var d);
        var diag = Assert.Single(d.Diagnostics, x => x.Code == "AOL3008");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
        Assert.False(d.HasErrors);
    }

    [Fact]
    public void UsesUndeclaredAndUnimported_IsOnlyAWarning()
    {
        var checker = CheckSource("module m\nagent A { role \"x\" uses SomeExternalTool }", out var d);
        var diag = Assert.Single(d.Diagnostics, x => x.Code == "AOL3006");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
    }

    [Fact]
    public void UsesImportedName_DoesNotWarn()
    {
        CheckSource("""
            module m
            import std.tools.web.Search
            agent A { role "x" uses Search }
            """, out var d);
        Assert.DoesNotContain(d.Diagnostics, x => x.Code == "AOL3006");
    }
}
