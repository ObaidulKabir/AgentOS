using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Language.Tests;

public class DeclaredWorkTests
{
    private const string Source = """
        module demo.summarize

        capability Summarize(text: Text) -> Text {
          effects none
        }

        agent Summarizer {
          role "You summarize the input."
          provides Summarize
        }

        application SummarizeOnce {
          input text: Text

          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
            outcome summary = summarize.output
          }
        }
        """;

    [Fact]
    public void FirstAchievementWorkItemIsReadFromTheCompiledModule()
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(Source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.ToString())));

        var work = DeclaredWork.FirstAchievement(Lowering.Lower(module, checker.Binder));

        Assert.NotNull(work);
        Assert.Equal("SummarizeOnce", work.ApplicationName);
        Assert.Equal("summarize", work.WorkItemName);
        Assert.Equal("Summarizer", work.Assignee);
        Assert.Equal("Text", work.ArtifactType);
        Assert.Contains("summarize the input", work.Instruction, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("input text: Text", new[] { "text" })]
    [InlineData("input limit: Duration = 30 min\n  input text: Text\n  input tone: Text = \"plain\"", new[] { "text" })]
    [InlineData("input limit: Duration = 30 min\n  input text: Text = \"none\"\n  input tone: Text = \"plain\"", new[] { "text" })]
    public void TheRunsTextStandsForTheInputsWithoutADefaultOrElseTheFirstText(string inputs, string[] expected)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(Source.Replace("input text: Text", inputs, StringComparison.Ordinal), diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.ToString())));

        var work = DeclaredWork.FirstAchievement(Lowering.Lower(module, checker.Binder))!;

        Assert.Equal(expected, work.TextInputs!);
        Assert.Equal(["text"], work.Parameters!);
    }

    [Fact]
    public void AModuleWithNoAchievementObjectiveYieldsNothing()
    {
        var compiled = new CompiledModule("demo", []);
        Assert.Null(DeclaredWork.FirstAchievement(compiled));
    }
}
