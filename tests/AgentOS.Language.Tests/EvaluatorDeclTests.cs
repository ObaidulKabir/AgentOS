using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class EvaluatorDeclTests
{
    private const string Prelude = """
        module m
        artifact Brief { title: Text }
        artifact Findings { topic: Text }

        evaluator Readability(subject: Brief) -> Score
          implemented by dotnet "Acme.Quality.ReadabilityEvaluator"
          effects none

        evaluator Faithfulness(subject: Brief, findings: Findings) -> Score
          judged by model {
            rubric = "Score how well every sentence is supported by the findings."
            model { require tier >= advanced }
          }

        evaluator OtherThing(subject: Findings) -> Score
          implemented by dotnet "Acme.Other"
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
    public void BothEvaluatorKinds_Parse()
    {
        var (module, d) = Parse(Prelude);
        Assert.Empty(d.Diagnostics);
        var evals = module.Declarations.OfType<EvaluatorDecl>().ToList();
        Assert.Equal(3, evals.Count);

        var readability = evals[0];
        Assert.Equal(EvaluatorKind.Extension, readability.Kind);
        Assert.Equal("dotnet", readability.Host);
        Assert.Equal("Acme.Quality.ReadabilityEvaluator", readability.Implementation);

        var faith = evals[1];
        Assert.Equal(EvaluatorKind.Model, faith.Kind);
        Assert.NotNull(faith.Rubric);
        Assert.Single(faith.Model!.Requirements);
        Assert.Equal(2, faith.Parameters.Count);
    }

    [Fact]
    public void EvaluatorWithoutImplementationOrJudgement_IsADiagnostic()
    {
        var (_, d) = Parse("module m\nevaluator E(x: Text) -> Score");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL2019");
    }

    [Fact]
    public void ModelEvaluatorWithoutRubric_IsAnError()
    {
        var d = Check("module m\nevaluator E(x: Text) -> Score judged by model { model { require tier >= advanced } }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3015");
    }

    [Fact]
    public void ContractCallingDeclaredEvaluators_ChecksCleanly()
    {
        var d = Check(Prelude + """

            contract C(findings: Findings) for Brief {
              require Faithfulness(subject, findings) >= 0.8 independent by modelFamily
              advise Readability(subject) >= 0.6
              require size(subject.title) <= 120
            }
            """);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void ContractCallingUnknownEvaluator_IsOnlyAWarning()
    {
        var d = Check(Prelude + "\ncontract C for Brief { require Mystery(subject) >= 1 }");
        var diag = Assert.Single(d.Diagnostics, x => x.Code == "AOL3013");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
    }

    [Fact]
    public void EvaluatorCalledWithWrongArgumentCount_IsAnError()
    {
        var d = Check(Prelude + "\ncontract C for Brief { require Faithfulness(subject) >= 0.8 }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3016");
    }

    [Fact]
    public void EvaluatorForWrongSubjectType_IsAnError()
    {
        // OtherThing judges Findings, but the contract is for Brief (AOL §5.6).
        var d = Check(Prelude + "\ncontract C for Brief { require OtherThing(subject) >= 0.5 }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3014");
    }

    [Fact]
    public void Evaluators_RoundTripThroughFormatter_WithSameCsm()
    {
        var (module, d) = Parse(Prelude);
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
    public void Evaluators_LowerToCsmWithTheirDetails()
    {
        var (module, _) = Parse(Prelude);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);

        var faith = Assert.IsType<EvaluatorCsm>(compiled.FindById("m/evaluator:Faithfulness"));
        Assert.Equal("Model", faith.EvaluatorKind);
        Assert.NotNull(faith.RubricSource);
        Assert.Single(faith.ModelRequirements);

        var readability = Assert.IsType<EvaluatorCsm>(compiled.FindById("m/evaluator:Readability"));
        Assert.Equal("Acme.Quality.ReadabilityEvaluator", readability.Implementation);

        using var doc = System.Text.Json.JsonDocument.Parse(CanonicalJson.Serialize(compiled));
        var node = doc.RootElement.GetProperty("Nodes").EnumerateArray()
            .First(n => n.GetProperty("Name").GetString() == "Faithfulness");
        Assert.True(node.TryGetProperty("RubricSource", out _));
    }
}
