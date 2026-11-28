using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class UnionMatchTests
{
    private const string VerdictUnion = "union Verdict { Approved, Rejected(reason: Text), NeedsInfo(questions: List<Text>) }";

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
    public void UnionDecl_ParsesBareAndFieldedCases()
    {
        var (module, d) = Parse($"module m\n{VerdictUnion}");
        Assert.Empty(d.Diagnostics);
        var u = module.Declarations.OfType<UnionDecl>().Single();
        Assert.Equal(3, u.Cases.Count);
        Assert.Empty(u.Cases[0].Fields);
        Assert.Equal("reason", u.Cases[1].Fields[0].Name);
        Assert.Equal("Text", u.Cases[1].Fields[0].Type.Name);
        Assert.Equal("List", u.Cases[2].Fields[0].Type.Name);
    }

    [Fact]
    public void MatchExpr_ParsesArmsWithAndWithoutBindings()
    {
        var (module, d) = Parse($$"""
            module m
            {{VerdictUnion}}
            type X { a: Decimal where value == match v { Approved -> 1.0, Rejected(reason) -> 0.0, NeedsInfo(questions) -> 0.5 } }
            """);
        Assert.Empty(d.Diagnostics);
        var field = module.Declarations.OfType<TypeDecl>().Single().Fields[0];
        var eq = Assert.IsType<BinaryExpr>(field.Type.Refinement);
        var match = Assert.IsType<MatchExpr>(eq.Right);
        Assert.Equal(3, match.Arms.Count);
        Assert.Empty(match.Arms[0].Bindings);
        Assert.Equal(["reason"], match.Arms[1].Bindings);
    }

    [Fact]
    public void ExhaustiveMatch_ChecksCleanly()
    {
        var d = Check($$"""
            module m
            {{VerdictUnion}}
            test "x" {
              expect match 1 { Approved -> true, Rejected(reason) -> true, NeedsInfo(questions) -> true }
            }
            """);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void NonExhaustiveMatch_IsAnError()
    {
        var d = Check($$"""
            module m
            {{VerdictUnion}}
            test "x" {
              expect match 1 { Approved -> true, Rejected(reason) -> true }
            }
            """);
        var diag = Assert.Single(d.Diagnostics, x => x.Code == "AOL3030");
        Assert.Contains("NeedsInfo", diag.Message);
    }

    [Fact]
    public void MatchOnUnknownCaseName_IsAnError()
    {
        var d = Check($$"""
            module m
            {{VerdictUnion}}
            test "x" {
              expect match 1 { Approved -> true, Mystery -> false }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3028");
    }

    [Fact]
    public void MatchMixingCasesFromTwoUnions_IsAnError()
    {
        var d = Check("""
            module m
            union A { X, Y }
            union B { Z, W }
            test "t" {
              expect match 1 { X -> true, Z -> false }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3029");
    }

    [Fact]
    public void ExhaustivenessCheck_FindsMatchInsideContractCriterion()
    {
        // Confirms the centralized scan reaches match expressions nested in a contract
        // criterion, not just in a test's expect.
        var d = Check($$"""
            module m
            {{VerdictUnion}}
            contract C for Text {
              require match 1 { Approved -> true, Rejected(r) -> false }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3030");
    }

    [Fact]
    public void NestedMatch_InsideArmBody_IsAlsoChecked()
    {
        var d = Check($$"""
            module m
            {{VerdictUnion}}
            test "x" {
              expect match 1 {
                Approved -> match 2 { Approved -> true, Rejected(r) -> false },
                Rejected(r) -> true,
                NeedsInfo(q) -> true
              }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3030"); // the nested match is missing NeedsInfo
    }

    [Fact]
    public void Union_RoundTripsThroughFormatter_WithSameCsm()
    {
        var (module, d) = Parse($"module m\n{VerdictUnion}");
        Assert.Empty(d.Diagnostics);
        var once = ModulePrinter.Print(module);
        var (reparsed, d2) = Parse(once);
        Assert.Empty(d2.Diagnostics);
        Assert.Equal(once, ModulePrinter.Print(reparsed));

        static string Csm(ModuleFile m)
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
    public void MatchExpression_RoundTripsThroughFormatter()
    {
        const string src = """
            module m
            union V { A, B(x: Int) }
            type T { f: Int where f == match 1 { A -> 1, B(x) -> x } }
            """;
        var (module, d) = Parse(src);
        Assert.Empty(d.Diagnostics);
        var once = ModulePrinter.Print(module);
        var (reparsed, d2) = Parse(once);
        Assert.Empty(d2.Diagnostics);
        Assert.Equal(once, ModulePrinter.Print(reparsed));
    }

    [Fact]
    public void Union_LowersToCsmWithCasesAndFields()
    {
        var (module, _) = Parse($"module m\n{VerdictUnion}");
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        var union = Assert.IsType<UnionTypeCsm>(compiled.FindById("m/union:Verdict"));
        Assert.Equal(3, union.Cases.Count);
        Assert.Equal("reason", union.Cases[1].Fields[0].Name);

        using var doc = System.Text.Json.JsonDocument.Parse(CanonicalJson.Serialize(compiled));
        var node = doc.RootElement.GetProperty("Nodes").EnumerateArray().Single(n => n.GetProperty("Kind").GetString() == "union");
        Assert.True(node.TryGetProperty("Cases", out _));
    }

    [Fact]
    public void Evaluator_MatchesOnTaggedMapByCaseField()
    {
        // A union value at runtime is a map with a "case" key (Evaluator.EvalMatch's doc comment).
        var result = EvalExpr("""
            match v { Approved -> 'ok', Rejected(reason) -> reason, NeedsInfo(questions) -> size(questions) }
            """, new Dictionary<string, object?> { ["case"] = "Rejected", ["reason"] = "too short" });
        Assert.Equal("too short", result);
    }

    [Fact]
    public void Evaluator_BindsArmFieldsByNameFromTheTaggedMap()
    {
        var result = EvalExpr(
            "match v { Approved -> 0, NeedsInfo(questions) -> size(questions), Rejected(reason) -> 1 }",
            new Dictionary<string, object?> { ["case"] = "NeedsInfo", ["questions"] = new List<object?> { "a", "b", "c" } });
        Assert.Equal(3L, result);
    }

    [Fact]
    public void Evaluator_SubjectWithNoCaseField_ThrowsClearError()
    {
        var ex = Assert.Throws<AgentOS.Language.Evaluation.EvaluationException>(() =>
            EvalExpr("match v { Approved -> 1 }", new Dictionary<string, object?> { ["x"] = 1L }));
        Assert.Contains("no string 'case' field", ex.Message);
    }

    [Fact]
    public void Evaluator_SubjectThatIsNotAMap_ThrowsClearError()
    {
        var ex = Assert.Throws<AgentOS.Language.Evaluation.EvaluationException>(() =>
            EvalExpr("match v { Approved -> 1 }", 5L));
        Assert.Contains("needs a tagged record", ex.Message);
    }

    [Fact]
    public void Evaluator_CaseWithNoMatchingArm_ThrowsClearError()
    {
        var ex = Assert.Throws<AgentOS.Language.Evaluation.EvaluationException>(() =>
            EvalExpr("match v { Approved -> 1 }", new Dictionary<string, object?> { ["case"] = "Rejected" }));
        Assert.Contains("no arm for case 'Rejected'", ex.Message);
    }

    [Fact]
    public void Evaluator_NestedMatch_CanReferenceOuterArmBinding()
    {
        var outer = new Dictionary<string, object?>
        {
            ["case"] = "Rejected",
            ["reason"] = new Dictionary<string, object?> { ["case"] = "NeedsInfo", ["questions"] = new List<object?> { "x" } },
        };
        var result = EvalExpr(
            "match v { Approved -> 0, Rejected(reason) -> match reason { Approved -> -1, NeedsInfo(questions) -> size(questions) } }",
            outer);
        Assert.Equal(1L, result);
    }

    private static object? EvalExpr(string source, object? subjectValue)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).Tokenize();
        var expr = new Parser(tokens, diagnostics).ParseExpression();
        Assert.Empty(diagnostics.Diagnostics);
        var context = AgentOS.Language.Evaluation.EvalContext.Empty.WithVariable("v", subjectValue);
        return AgentOS.Language.Evaluation.Evaluator.Evaluate(expr, context);
    }
}
