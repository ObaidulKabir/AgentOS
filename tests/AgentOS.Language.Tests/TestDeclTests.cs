using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class TestDeclTests
{
    private static (ModuleFile Module, DiagnosticBag Diags) Parse(string source)
    {
        var d = new DiagnosticBag();
        return (Parser.Parse(source, d), d);
    }

    [Fact]
    public void ManyTests_RunInParallelButReportInDeclarationOrder()
    {
        var source = "module m\n" + string.Join("\n", Enumerable.Range(1, 64).Select(n =>
            $"test \"t{n}\" {{ given x = {n}\n expect [1, 2, 3].all(v, v + x > x) && x == {n} }}"));
        var (module, d) = Parse(source);
        Assert.Empty(d.Diagnostics);

        var results = TestRunner.Run(module, ".");

        Assert.Equal(Enumerable.Range(1, 64).Select(n => "t" + n), results.Select(r => r.Description));
        Assert.All(results, r => Assert.True(r.Passed, r.FailureReason));
    }

    [Fact]
    public void TestDecl_ParsesGivensAndExpects()
    {
        var (module, d) = Parse("""
            module m
            test "basic arithmetic holds" {
              given x = 2
              given y: Int = 3
              expect x + y == 5
              expect x < y
            }
            """);
        Assert.Empty(d.Diagnostics);
        var test = module.Declarations.OfType<TestDecl>().Single();
        Assert.Equal("basic arithmetic holds", test.Description);
        Assert.Equal(2, test.Givens.Count);
        Assert.Null(test.Givens[0].Type);
        Assert.Equal("Int", test.Givens[1].Type!.Name);
        Assert.Equal(2, test.Expects.Count);
    }

    [Fact]
    public void UnknownStatementInTestBody_IsADiagnostic()
    {
        var (_, d) = Parse("module m\ntest \"x\" { frobnicate }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL2022");
    }

    [Fact]
    public void TestDecl_RoundTripsThroughFormatter()
    {
        var (module, d) = Parse("""
            module m
            test "x" {
              given a = 1
              expect a == 1
            }
            """);
        Assert.Empty(d.Diagnostics);
        var once = ModulePrinter.Print(module);
        var (reparsed, d2) = Parse(once);
        Assert.Empty(d2.Diagnostics);
        Assert.Equal(once, ModulePrinter.Print(reparsed));
    }

    [Fact]
    public void TestDecl_IsNotLoweredToACsmNode()
    {
        var (module, _) = Parse("module m\ntest \"x\" { expect 1 == 1 }");
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Csm.Lowering.Lower(module, checker.Binder);
        Assert.Empty(compiled.Nodes); // AOL §12.3: tests are excluded from the deployed package
    }

    [Fact]
    public void Runner_PassingExpect_ReportsPass()
    {
        var (module, _) = Parse("module m\ntest \"ok\" { given x = 2\n expect x + 1 == 3 }");
        var result = Assert.Single(TestRunner.Run(module, "."));
        Assert.True(result.Passed);
        Assert.Null(result.FailureReason);
    }

    [Fact]
    public void Runner_FailingExpect_ReportsFailureWithExpression()
    {
        var (module, _) = Parse("module m\ntest \"bad\" { expect 1 == 2 }");
        var result = Assert.Single(TestRunner.Run(module, "."));
        Assert.False(result.Passed);
        Assert.Contains("1 == 2", result.FailureReason);
    }

    [Fact]
    public void Runner_LaterGivenCanReferenceEarlierGiven()
    {
        var (module, _) = Parse("module m\ntest \"x\" { given a = 2\n given b = a * 3\n expect b == 6 }");
        Assert.True(Assert.Single(TestRunner.Run(module, ".")).Passed);
    }

    [Fact]
    public void Runner_UnboundIdentifierInExpect_FailsWithReason()
    {
        var (module, _) = Parse("module m\ntest \"x\" { expect noSuchVar == 1 }");
        var result = Assert.Single(TestRunner.Run(module, "."));
        Assert.False(result.Passed);
        Assert.Contains("Unbound identifier", result.FailureReason);
    }

    [Fact]
    public void Runner_FixtureLoadsRealJsonFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aos-fixture-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "findings.json"), """{"topic": "x", "claims": [1, 2, 3]}""");
            var (module, _) = Parse("""
                module m
                test "fixture loads" {
                  given findings = fixture("findings.json")
                  expect findings.topic == 'x'
                  expect size(findings.claims) == 3
                }
                """);
            var result = Assert.Single(TestRunner.Run(module, dir));
            Assert.True(result.Passed, result.FailureReason);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Runner_MissingFixtureFile_FailsWithClearReason()
    {
        var (module, _) = Parse("module m\ntest \"x\" { given f = fixture(\"no-such-file.json\")\n expect true }");
        var result = Assert.Single(TestRunner.Run(module, Path.GetTempPath()));
        Assert.False(result.Passed);
        Assert.Contains("Fixture not found", result.FailureReason);
    }
}
