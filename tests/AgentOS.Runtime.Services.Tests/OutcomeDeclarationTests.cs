using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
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
    [InlineData(" accept AnswersTheQuestion(question)", "AnswersTheQuestion", false)]
    [InlineData(" accept Sourced(gather.output)", "Sourced", true)]
    [InlineData("", null, false)]
    public void DeploymentChecksTheOutcomeAndWarnsWhenItsContractDoesNotTakeTheInput(string clause, string? contract, bool inputWarning)
    {
        var source = Source.Replace(" accept AnswersTheQuestion(question)", clause, StringComparison.Ordinal);
        var (_, compiled) = Compile(source);
        var deployment = Deploy(CsmReader.Read(CanonicalJson.Serialize(compiled))).Deployment!;
        Assert.Equal(new OutcomeDeclaration("report", "compose", contract), deployment.Outcome!.Declaration);
        Assert.Equal(contract, deployment.Outcome.Contract?.Contract);
        Assert.DoesNotContain(deployment.Warnings, w => w.Contains("not checked yet", StringComparison.Ordinal));
        Assert.Equal(inputWarning, deployment.Warnings.Any(w => w.Contains("outcome 'report'", StringComparison.Ordinal) && w.Contains("does not take the application's input", StringComparison.Ordinal)));
        Assert.False(deployment.Gates.ContainsKey("report"));
        Assert.Equal("Sourced", deployment.Gates["compose"].Contract);
    }

    [Theory]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion(backup)", "a contract argument must name")]
    [InlineData("AnswersTheQuestion(question)", "Missing(question)", "names no contract 'Missing'")]
    [InlineData("AnswersTheQuestion(question)", "AnswersTheQuestion()", "takes 1 argument(s), found 0")]
    [InlineData("\"compose.output\"", "\"compose.output.body\"", "must name a work item's output")]
    public void DeploymentOfCanonicalCsmRefusesAnOutcomeContractItCannotBind(string valid, string invalid, string reason)
    {
        var result = DeployBuiltBefore(valid, invalid);
        Assert.Null(result.Deployment);
        Assert.Contains("outcome 'report'", result.Error, StringComparison.Ordinal);
        Assert.Contains(reason, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void APackageBuiltBeforeOutcomesWereCheckedStillDeploysWhenItsOutcomeIsNotAWorkItemsOutput()
    {
        // The compiler refuses this now. It did not when such a package was built, and the package has no outcome contract (AC-9).
        var deployed = DeployBuiltBefore("\"compose.output\"", "\"compose.output.body\"", Source.Replace(" accept AnswersTheQuestion(question)", "", StringComparison.Ordinal));
        Assert.True(deployed.Deployment is not null, deployed.Error);
        Assert.Null(deployed.Deployment!.Outcome);
        Assert.Contains("outcome 'report' of objective 'Answer' is not recorded: 'compose.output.body' is not the output of a work item in the same objective", deployed.Deployment.Warnings);
        Assert.Equal("Sourced", deployed.Deployment.Gates["compose"].Contract);
    }

    [Fact]
    public void APackageWhoseWorkContractIsGivenAnUnavailableInputStillDeploysAndIsReported()
    {
        var deployed = DeployBuiltBefore("Sourced(gather.output)", "Sourced(backup)");
        Assert.True(deployed.Deployment is not null, deployed.Error);
        Assert.Contains(deployed.Deployment!.Warnings, w => w.Contains("quality gate 'Sourced' of work item 'compose': parameter 'findings' is given neither", StringComparison.Ordinal));
        Assert.Equal("Sourced", deployed.Deployment.Gates["compose"].Contract);
    }

    [Fact]
    public void AnOutcomeContractThatCannotBeDecidedIsReportedAtDeployment()
    {
        // Its criterion has no evaluator the runtime can run, so every execution would end as Failed after all its work.
        var deployment = Deploy(Compile(Source).Compiled).Deployment!;
        Assert.Contains(
            "contract 'AnswersTheQuestion' of outcome 'report' of objective 'Answer': a mandatory criterion cannot be decided, so no execution can complete until it can",
            deployment.Warnings);
    }

    [Theory]
    [InlineData("advise contains(subject.body, question)", true)]
    [InlineData("", true)]
    [InlineData("require contains(subject.body, question)", false)]
    public void AnOutcomeContractThatAcceptsEveryResultIsReportedAtDeployment(string criteria, bool reported)
    {
        var deployment = Deploy(Compile(Source.Replace("{ require contains(subject.body, question) }", "{ " + criteria + " }", StringComparison.Ordinal)).Compiled).Deployment!;
        const string Warning = "contract 'AnswersTheQuestion' of outcome 'report' of objective 'Answer' has no 'require' criterion, so it accepts every result";
        Assert.Equal(reported, deployment.Warnings.Contains(Warning));
    }

    [Fact]
    public void OnlyTheObjectiveThatRunsHasAnOutcomeToReach()
    {
        var source = Source.Replace(
            "work elsewhere = Gather(question) by Researcher", "work elsewhere = Gather(question) by Researcher\n    outcome other = elsewhere.output", StringComparison.Ordinal);
        Assert.NotEqual(Source, source);
        Assert.Equal("report", Deploy(Compile(source).Compiled).Deployment!.Outcome!.Declaration.Name);
    }

    [Fact]
    public void ARepairStepOfAnOutcomeContractIsReportedAsNotRun()
    {
        var source = Source.Replace("contains(subject.body, question) }", "contains(subject.body, question) remediate { revise max 2 fail } }", StringComparison.Ordinal);
        Assert.NotEqual(Source, source);
        var deployment = Deploy(Compile(source).Compiled).Deployment!;
        Assert.Contains("contract 'AnswersTheQuestion' of outcome 'report' of objective 'Answer': remediation step 'revise' is not run yet", deployment.Warnings);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData(" remediate { revise fail }", 1)]
    [InlineData(" remediate { revise max 2 fail }", 2)]
    [InlineData(" remediate { revise max 0 fail }", 0)]
    [InlineData(" remediate { retry max 3 fail }", 0)]
    public void TheOutcomeCarriesTheNumberOfRepairsItsContractAllows(string remediation, int repairs)
    {
        var source = Source.Replace("contains(subject.body, question) }", "contains(subject.body, question)" + remediation + " }", StringComparison.Ordinal);
        Assert.Equal(remediation.Length == 0, source == Source);

        var outcome = Deploy(Compile(source).Compiled).Deployment!.Outcome!;

        Assert.Equal(new OutcomeDeclaration("report", "compose", "AnswersTheQuestion", repairs), outcome.Declaration);
    }

    [Fact]
    public void OnlyTheHostMayAskForARepair()
    {
        var caller = new PrincipalId("corp:caller");
        var catalog = Deployment.FromCompiled(Compile(Source).Compiled, Tenant, Host, [caller]).Deployment!.Catalog;

        bool May(PrincipalId issuer) =>
            catalog.HasGrant(Tenant, issuer, AdmissionActions.WorkRepair, [ResourcePattern.Execution("any")], DateTimeOffset.UnixEpoch);

        Assert.True(May(Host.Id));
        Assert.All([new PrincipalId(QualityGates.EnginePrincipal), new PrincipalId("Writer"), new PrincipalId("Researcher"), caller], issuer => Assert.False(May(issuer)));
    }

    private static DeploymentCompilation DeployBuiltBefore(string valid, string old, string source = Source)
    {
        var json = CanonicalJson.Serialize(Compile(source).Compiled);
        Assert.Contains(valid, json, StringComparison.Ordinal);
        return Deploy(CsmReader.Read(json.Replace(valid, old, StringComparison.Ordinal)));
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
