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

    [Fact]
    public void AModuleWithNoAchievementObjectiveYieldsNothing()
    {
        var compiled = new CompiledModule("demo", []);
        Assert.Null(DeclaredWork.FirstAchievement(compiled));
    }
}
