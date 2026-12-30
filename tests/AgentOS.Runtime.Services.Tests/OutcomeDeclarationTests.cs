using AgentOS.Abstractions;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Runtime.Services.Tests;

public class OutcomeDeclarationTests
{
    private const string Source = """
        module demo.answer

        artifact Findings { notes: Text }
        artifact Report { body: Text }
        capability Gather(question: Text) -> Findings { effects none }
        capability Compose(question: Text, findings: Findings) -> Report { effects none }
        agent Researcher { provides Gather }
        agent Writer { provides Compose }
        contract Sourced(findings: Findings) for Report { require size(subject.body) > 0 }
        contract AnswersTheQuestion(question: Text) for Report { require contains(subject.body, question) }

        application App {
          input question: Text
          input backup: Text = "Default goal"
          objective Answer achievement {
            work gather = Gather(question) by Researcher
            work compose = Compose(question, gather.output) by Writer accept Sourced(gather.output)
            outcome report = compose.output accept AnswersTheQuestion(question)
          }
          objective Another achievement {
            work elsewhere = Gather(question) by Researcher
          }
        }
        """;

    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-test"), CommandOrigin.System);

    [Fact]
    public void AdrObjectiveFormatsUnchangedAndRoundTripsThroughCanonicalCsm()
    {
        var (formatted, compiled) = Compile(Source);
        Assert.Equal(ObjectiveText(Source), ObjectiveText(formatted));

        var json = CanonicalJson.Serialize(compiled);
        var wrapped = Source.Replace(" accept AnswersTheQuestion", "\n      accept AnswersTheQuestion", StringComparison.Ordinal);
        Assert.Equal(formatted, Compile(wrapped).Formatted);
        Assert.Equal(json, CanonicalJson.Serialize(Compile(formatted).Compiled));

        var read = CsmReader.Read(json);
        Assert.Equal(json, CanonicalJson.Serialize(read));
        var objective = read.Nodes.OfType<ApplicationVersionCsm>().Single().Objectives[0];
        Assert.Equal("report", objective.OutcomeName);
        Assert.Equal("compose.output", objective.OutcomeSource);
        Assert.Equal("AnswersTheQuestion(question)", objective.OutcomeAcceptContractSource);
        Assert.Equal("Sourced(gather.output)", objective.WorkItems[1].AcceptContractSource);
        Assert.NotNull(Deploy(read).Deployment);
    }

    [Theory]
    [InlineData("compose.output accept AnswersTheQuestion(question)", "question", "AOL3047")]
    [InlineData("compose.output", "elsewhere.output", "AOL3047")]
    [InlineData("compose.output", "compose?.output", "AOL3047")]
    [InlineData("compose.output", "gather.output", "AOL3011")]
    [InlineData("AnswersTheQuestion(question)", """AnswersTheQuestion("goal")""", "AOL3048")]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion(backup)", "AOL3048")]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion(elsewhere.output)", "AOL3048")]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion(gather.output.notes)", "AOL3048")]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion()", "AOL3012")]
    [InlineData("AnswersTheQuestion(question)", "Missing(question)", "AOL3010")]
    public void InvalidOutcomesAreRefusedOnTheirSourceLine(string old, string replacement, string code) =>
        RefusedOnLine(Source.Replace(old, replacement, StringComparison.Ordinal), code, "outcome report");

    [Theory]
    [InlineData("backup")]
    [InlineData("elsewhere.output")]
    [InlineData("compose.output")]
    [InlineData("question + backup")]
    public void WorkContractCannotReadAnUnavailableArgument(string argument) =>
        RefusedOnLine(Source.Replace("accept Sourced(gather.output)", $"accept Sourced({argument})", StringComparison.Ordinal),
            "AOL3048", "work compose");

    [Fact]
    public void AnApplicationWithTwoRequiredInputsCannotBindOneAsTheOriginalInput() =>
        RefusedOnLine(Source.Replace(" = \"Default goal\"", "", StringComparison.Ordinal), "AOL3048", "outcome report");

    [Fact]
    public void AWorkGateOutputReferenceAloneMakesTheProducerRunFirst()
    {
        var source = Source.Replace("Compose(question, gather.output)", "Compose(question, question)", StringComparison.Ordinal);
        var (_, compiled) = Compile(source);
        Assert.Equal(["gather"], DeclaredWork.AchievementPlan(compiled)!.Single(item => item.WorkItemName == "compose").DependsOn);
    }

    [Theory]
    [InlineData(" accept AnswersTheQuestion(question)", true, false)]
    [InlineData(" accept Sourced(gather.output)", true, true)]
    [InlineData("", false, false)]
    public void DeploymentWarnsAboutUncheckedOutcomesAndMissingInput(string clause, bool uncheckedWarning, bool inputWarning)
    {
        var source = Source.Replace(" accept AnswersTheQuestion(question)", clause, StringComparison.Ordinal);
        var (_, compiled) = Compile(source);
        var deployment = Deploy(CsmReader.Read(CanonicalJson.Serialize(compiled))).Deployment!;
        Assert.Equal(uncheckedWarning, deployment.Warnings.Any(w => w.Contains("outcome 'report'", StringComparison.Ordinal) && w.EndsWith("is not checked yet", StringComparison.Ordinal)));
        Assert.Equal(inputWarning, deployment.Warnings.Any(w => w.Contains("outcome 'report'", StringComparison.Ordinal) && w.Contains("does not take the application's input", StringComparison.Ordinal)));
        Assert.False(deployment.Gates.ContainsKey("report"));
        Assert.Equal("Sourced", deployment.Gates["compose"].Contract);
    }

    [Theory]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion(backup)", "outcome 'report'")]
    [InlineData("Sourced(gather.output)", "Sourced(backup)", "work item 'compose'")]
    public void DeploymentOfCanonicalCsmRefusesUnsupportedContractArguments(string valid, string invalid, string owner)
    {
        var (_, compiled) = Compile(Source);
        var json = CanonicalJson.Serialize(compiled).Replace(valid, invalid, StringComparison.Ordinal);
        var result = Deploy(CsmReader.Read(json));
        Assert.Null(result.Deployment);
        Assert.Contains(owner, result.Error, StringComparison.Ordinal);
        Assert.Contains("a contract argument must name", result.Error, StringComparison.Ordinal);
    }

    private static DeploymentCompilation Deploy(CompiledModule compiled) =>
        Deployment.FromCompiled(compiled, Tenant, Host, []);

    private static (string Formatted, CompiledModule Compiled) Compile(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics));
        return (ModulePrinter.Print(module), Lowering.Lower(module, checker.Binder));
    }

    private static void RefusedOnLine(string source, string code, string marker)
    {
        var compilation = Deployment.Compile(source, Tenant, Host, []);
        Assert.Null(compilation.Deployment);
        var error = Assert.Single(compilation.Diagnostics.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(code, error.Code);
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal(Array.FindIndex(lines, line => line.Contains(marker, StringComparison.Ordinal)) + 1, error.Span.Line);
    }

    private static string ObjectiveText(string source) =>
        source.ReplaceLineEndings("\n").Split("  objective Answer", StringSplitOptions.None)[1].Split("\n  }", StringSplitOptions.None)[0];
}
