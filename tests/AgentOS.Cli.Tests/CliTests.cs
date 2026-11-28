using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Cli.Tests;

public class CliTests
{
    private static (int ExitCode, string Stdout, string Stderr) RunDirect(string[] args, IExecutionStore? store = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exitCode = Cli.Run(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Writes <paramref name="source"/> to a temp .aol file and runs <c>aos &lt;extraArgs&gt; &lt;path&gt;</c>.</summary>
    private static (int ExitCode, string Stdout, string Stderr) RunWithTempFile(string source, params string[] extraArgs) =>
        RunWithTempFile(source, null, extraArgs);

    private static (int ExitCode, string Stdout, string Stderr) RunWithTempFile(string source, IExecutionStore? store, params string[] extraArgs)
    {
        var path = Path.Combine(Path.GetTempPath(), $"aos-cli-test-{Guid.NewGuid():N}.aol");
        File.WriteAllText(path, source);
        try
        {
            return RunDirect([..extraArgs, path], store);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private const string CleanSource = """
        module m
        type X {
          a: Int
        }
        """;

    private const string SourceWithCheckerError = """
        module m
        type X {
          a: NoSuchType
        }
        """;

    [Fact]
    public void NoArguments_PrintsUsageAndReturnsExitCode2()
    {
        var (exitCode, _, stderr) = RunDirect([]);
        Assert.Equal(2, exitCode);
        Assert.Contains("Usage", stderr);
    }

    [Fact]
    public void Help_PrintsUsageAndReturnsZero()
    {
        var (exitCode, stdout, _) = RunDirect(["--help"]);
        Assert.Equal(0, exitCode);
        Assert.Contains("Usage", stdout);
    }

    [Fact]
    public void UnknownCommand_ReturnsExitCode2()
    {
        var (exitCode, _, stderr) = RunDirect(["frobnicate"]);
        Assert.Equal(2, exitCode);
        Assert.Contains("unknown command", stderr);
    }

    [Fact]
    public void Check_OnCleanModule_ReturnsZeroAndReportsNoDiagnostics()
    {
        var (exitCode, stdout, _) = RunWithTempFile(CleanSource, "check");
        Assert.Equal(0, exitCode);
        Assert.Contains("no diagnostics", stdout);
    }

    [Fact]
    public void Check_OnFileWithCheckerError_ReturnsOneAndPrintsDiagnosticWithCode()
    {
        var (exitCode, stdout, _) = RunWithTempFile(SourceWithCheckerError, "check");
        Assert.Equal(1, exitCode);
        Assert.Contains("AOL3001", stdout);
        Assert.Contains("error", stdout);
    }

    [Fact]
    public void Check_OnMissingFile_ReturnsThreeAndPrintsToStderr()
    {
        var (exitCode, _, stderr) = RunDirect(["check", "/no/such/file.aol"]);
        Assert.Equal(3, exitCode);
        Assert.Contains("file not found", stderr);
    }

    [Fact]
    public void Check_WithWrongArgumentCount_ReturnsExitCode2()
    {
        var (exitCode, _, _) = RunDirect(["check"]);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void Fmt_PrintsCanonicalFormToStdout()
    {
        var (exitCode, stdout, _) = RunWithTempFile("module   m\ntype   X{a:Int}", "fmt");
        Assert.Equal(0, exitCode);
        Assert.Equal("module m\n\ntype X {\n  a: Int\n}\n", stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Fmt_OnFileThatDoesNotParse_ReturnsOneAndPrintsNothing()
    {
        var (exitCode, stdout, stderr) = RunWithTempFile("module m\ntype X { a: }", "fmt");
        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("does not parse", stderr);
    }

    [Fact]
    public void Test_RunsDeclaredTestsAndReportsPassFail()
    {
        var (exitCode, stdout, _) = RunWithTempFile(
            "module m\ntest \"ok\" { expect 1 + 1 == 2 }\ntest \"bad\" { expect 1 == 2 }", "test");
        Assert.Equal(1, exitCode);
        Assert.Contains("[PASS] ok", stdout);
        Assert.Contains("[FAIL] bad", stdout);
        Assert.Contains("1/2 passed", stdout);
    }

    [Fact]
    public void Test_OnModuleWithNoTests_ReportsSoAndReturnsZero()
    {
        var (exitCode, stdout, _) = RunWithTempFile(CleanSource, "test");
        Assert.Equal(0, exitCode);
        Assert.Contains("no test declarations found", stdout);
    }

    [Fact]
    public void Build_OnCleanModule_PrintsCanonicalJsonToStdout()
    {
        var (exitCode, stdout, _) = RunWithTempFile(CleanSource, "build");
        Assert.Equal(0, exitCode);
        Assert.Contains("\"ModuleName\":\"m\"", stdout);
        Assert.Contains("\"Kind\":\"type\"", stdout);
    }

    [Fact]
    public void Build_OnFileWithCheckerError_DoesNotProduceOutputAndReturnsOne()
    {
        var (exitCode, stdout, stderr) = RunWithTempFile(SourceWithCheckerError, "build");
        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("build failed", stderr);
    }

    [Fact]
    public void Build_WithOutputFlag_WritesToFileInsteadOfStdout()
    {
        var outPath = Path.Combine(Path.GetTempPath(), $"aos-cli-test-out-{Guid.NewGuid():N}.json");
        try
        {
            var (exitCode, stdout, stderr) = RunWithTempFile(CleanSource, "build", "-o", outPath);
            Assert.Equal(0, exitCode);
            Assert.Empty(stdout);
            Assert.True(File.Exists(outPath));
            Assert.Contains("\"ModuleName\":\"m\"", File.ReadAllText(outPath));
            Assert.Contains("wrote", stderr);
        }
        finally
        {
            if (File.Exists(outPath)) File.Delete(outPath);
        }
    }

    [Fact]
    public void RunLocal_PublishesTheRecordedModelResponse()
    {
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "a short summary");
        const string source = """
            module demo.summarize

            capability Summarize(text: Text) -> Text {
              effects none
            }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                allow call
                allow publish
              }
            }

            application SummarizeOnce {
              input text: Text

              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
                outcome summary = summarize.output
              }
            }
            """;
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, stdout, stderr) = RunWithTempFile(
                source, store, "run", "--local", "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(0, exitCode);
            Assert.Contains("offering pinned-1", stdout);
            Assert.Contains("a short summary", stdout);
            Assert.Contains("work summarize by Summarizer", stdout);
            Assert.DoesNotContain("run failed", stderr);
            Assert.Contains("event 1 Execution.Started", stdout);
            Assert.Contains("event 2 Step.Started", stdout);
            Assert.Contains("event 3 ModelCall.IntentRecorded", stdout);
            Assert.Contains("event 4 ModelCall.Completed", stdout);
            Assert.Contains("event 5 Artifact.Published", stdout);
            Assert.Contains("event 6 Step.Completed", stdout);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public void RunLocal_SameExecutionReusesTheJournaledResponse()
    {
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "a short summary");
        const string source = """
            module demo.summarize

            capability Summarize(text: Text) -> Text {
              effects none
            }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                allow call
                allow publish
              }
            }

            application SummarizeOnce {
              input text: Text

              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
                outcome summary = summarize.output
              }
            }
            """;
        var store = new InMemoryExecutionStore();
        var execution = Guid.NewGuid().ToString("n");
        try
        {
            var first = RunWithTempFile(
                source, store, "run", "--local", "--execution", execution, "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(0, first.ExitCode);
            Assert.Contains("a short summary", first.Stdout);

            File.WriteAllText(recording, "a different summary");
            var second = RunWithTempFile(
                source, store, "run", "--local", "--execution", execution, "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(0, second.ExitCode);
            Assert.Contains("a short summary", second.Stdout);
            Assert.DoesNotContain("a different summary", second.Stdout);
            Assert.Contains("event 6 Step.Completed", second.Stdout);
            Assert.DoesNotContain("event 7", second.Stdout);
            Assert.Equal(6, store.ExecutionEvents(new ExecutionId(execution)).Count);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public void RunLocal_PolicyDenyStopsThePublish()
    {
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "a short summary");
        const string source = """
            module demo.summarize

            capability Summarize(text: Text) -> Text {
              effects none
            }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                allow call
                allow publish
              }
            }

            application SummarizeOnce {
              input text: Text

              policy Keep {
                deny publish
              }

              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
                outcome summary = summarize.output
              }
            }
            """;
        try
        {
            var (exitCode, stdout, stderr) = RunWithTempFile(
                source, "run", "--local", "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(1, exitCode);
            Assert.Contains("Policy denies this action.", stderr);
            Assert.Empty(stdout);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public void RunLocal_ModelCallBudgetStopsTheSecondCall()
    {
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "a short summary");
        const string source = """
            module demo.calls

            capability Summarize(text: Text) -> Text { effects none }
            capability Restate(text: Text) -> Text { effects none }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize, Restate
              autonomy {
                allow call
                allow publish
              }
            }

            application SummarizeOnce {
              input text: Text

              budget { modelCalls <= 1 }

              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
                work restate = Restate(summarize.output) by Summarizer
                outcome summary = restate.output
              }
            }
            """;
        try
        {
            var (exitCode, stdout, stderr) = RunWithTempFile(
                source, "run", "--local", "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(1, exitCode);
            Assert.Contains("The model-call budget is exhausted.", stderr);
            Assert.Empty(stdout);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }
}
