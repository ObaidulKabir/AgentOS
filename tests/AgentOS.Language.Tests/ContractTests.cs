using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class ContractTests
{
    private const string Contract = """
        contract BriefAcceptance(findings: ResearchFindings) for Brief {
          require CitationCoverage(subject, findings) == 1.0
          require Consistency(subject, findings) >= 0.8
            independent by modelFamily
          require Tone(subject) >= 0.5 independent L2
          advise Readability(subject) >= 0.6

          remediate {
            revise max 2
            escalate model max 1
            request waiver from editor
            fail
          }
        }
        """;

    private const string Module = $$"""
        module m
        artifact ResearchFindings { topic: Text }
        artifact Brief { title: Text }
        artifact Other { x: Text }
        capability Gather(topic: Text) -> ResearchFindings { effects none }
        capability Compose(f: ResearchFindings) -> Brief { effects none }
        capability MakeOther(f: ResearchFindings) -> Other { effects none }
        agent A { role "x" provides Gather, Compose, MakeOther }
        {{Contract}}
        """;

    private static (ModuleFile Module, DiagnosticBag Diags) Parse(string source)
    {
        var d = new DiagnosticBag();
        return (Parser.Parse(source, d), d);
    }

    private static DiagnosticBag Check(string source)
    {
        var (module, d) = Parse(source);
        Assert.Empty(d.Diagnostics);
        new Checker(module, d).Check();
        return d;
    }

    [Fact]
    public void Contract_ParsesCriteriaIndependenceAndRemediation()
    {
        var (module, d) = Parse(Module);
        Assert.Empty(d.Diagnostics);
        var c = module.Declarations.OfType<ContractDecl>().Single();
        Assert.Equal("Brief", c.SubjectType.Name);
        Assert.Single(c.Parameters);
        Assert.Equal(4, c.Criteria.Count);
        Assert.Equal([true, true, true, false], c.Criteria.Select(x => x.IsMandatory));
        Assert.Equal([null, "by modelFamily", "L2", null], c.Criteria.Select(x => x.Independence));
        Assert.Equal(["revise", "escalate model", "request waiver", "fail"], c.Remediation.Select(r => r.Kind));
        Assert.Equal(2, c.Remediation[0].MaxAttempts);
        Assert.Equal("editor", c.Remediation[2].Role);
    }

    [Fact]
    public void ContractWithoutParameters_Parses()
    {
        var (module, d) = Parse("module m\ncontract C for Brief { require ok(subject) }");
        Assert.Empty(d.Diagnostics);
        Assert.Empty(module.Declarations.OfType<ContractDecl>().Single().Parameters);
    }

    [Fact]
    public void AcceptingContractForMatchingType_ChecksCleanly()
    {
        var d = Check($$"""
            {{Module}}
            application App {
              input topic: Text
              objective O achievement {
                work g = Gather(topic) by A
                work c = Compose(g.output) by A accept BriefAcceptance(g.output)
              }
            }
            """);
        // The contract's evaluators are deliberately undeclared here: only advisory AOL3013 warnings, no errors.
        Assert.False(d.HasErrors);
        Assert.All(d.Diagnostics, x => Assert.Equal("AOL3013", x.Code));
    }

    [Fact]
    public void AcceptingContractForWrongOutputType_IsAnError()
    {
        var d = Check($$"""
            {{Module}}
            application App {
              input topic: Text
              objective O achievement {
                work g = Gather(topic) by A
                work o = MakeOther(g.output) by A accept BriefAcceptance(g.output)
              }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3011");
    }

    [Fact]
    public void AcceptingUndeclaredContract_IsAnError()
    {
        var d = Check($$"""
            {{Module}}
            application App {
              input topic: Text
              objective O achievement {
                work g = Gather(topic) by A accept NoSuchContract(g.output)
              }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3010");
    }

    [Fact]
    public void AcceptWithWrongArgumentCount_IsAnError()
    {
        var d = Check($$"""
            {{Module}}
            application App {
              input topic: Text
              objective O achievement {
                work g = Gather(topic) by A
                work c = Compose(g.output) by A accept BriefAcceptance()
              }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3012");
    }

    [Fact]
    public void ContractSubjectType_MustResolve()
    {
        var d = Check("module m\ncontract C for NoSuchType { require ok(subject) }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3001");
    }

    [Fact]
    public void UnknownRemediationStep_IsADiagnostic()
    {
        var (_, d) = Parse("module m\ncontract C for Text { remediate { dance } }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL2017");
    }

    [Fact]
    public void Contract_RoundTripsThroughFormatter_WithSameCsm()
    {
        var (module, d) = Parse(Module);
        Assert.Empty(d.Diagnostics);
        var once = ModulePrinter.Print(module);
        var (reparsed, d2) = Parse(once);
        Assert.Empty(d2.Diagnostics);
        Assert.Equal(once, ModulePrinter.Print(reparsed));

        string Csm(ModuleFile m)
        {
            var dd = new DiagnosticBag();
            var checker = new Checker(m, dd);
            checker.Check();
            Assert.False(dd.HasErrors);
            return CanonicalJson.Serialize(Lowering.Lower(m, checker.Binder));
        }
        Assert.Equal(Csm(module), Csm(reparsed));
    }

    [Fact]
    public void Contract_LowersToCsmWithAllFields()
    {
        var (module, _) = Parse(Module);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        var contract = Assert.IsType<ContractCsm>(compiled.FindById("m/contract:BriefAcceptance"));
        Assert.Equal("Brief", contract.SubjectType.Name);
        Assert.Equal(4, contract.Criteria.Count);
        Assert.Equal("by modelFamily", contract.Criteria[1].Independence);
        Assert.Equal(4, contract.Remediation.Count);

        using var doc = System.Text.Json.JsonDocument.Parse(CanonicalJson.Serialize(compiled));
        var node = doc.RootElement.GetProperty("Nodes").EnumerateArray()
            .Single(n => n.GetProperty("Kind").GetString() == "contract");
        Assert.True(node.TryGetProperty("Criteria", out _));
        Assert.True(node.TryGetProperty("Remediation", out _));
    }
}
