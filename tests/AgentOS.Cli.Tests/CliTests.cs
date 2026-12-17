using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Cli.Tests;

public class CliTests
{
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDirect(string[] args, IExecutionStore? store = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exitCode = await Cli.RunAsync(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Writes <paramref name="source"/> to a temp .aol file and runs <c>aos &lt;extraArgs&gt; &lt;path&gt;</c>.</summary>
    private static Task<(int ExitCode, string Stdout, string Stderr)> RunWithTempFile(string source, params string[] extraArgs) =>
        RunWithTempFile(source, null, extraArgs);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunWithTempFile(string source, IExecutionStore? store, params string[] extraArgs)
    {
        var path = Path.Combine(Path.GetTempPath(), $"aos-cli-test-{Guid.NewGuid():N}.aol");
        File.WriteAllText(path, source);
        try
        {
            return await RunDirect([..extraArgs, path], store);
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
    public async Task NoArguments_PrintsUsageAndReturnsExitCode2()
    {
        var (exitCode, _, stderr) = await RunDirect([]);
        Assert.Equal(2, exitCode);
        Assert.Contains("Usage", stderr);
    }

    [Fact]
    public async Task Help_PrintsUsageAndReturnsZero()
    {
        var (exitCode, stdout, _) = await RunDirect(["--help"]);
        Assert.Equal(0, exitCode);
        Assert.Contains("Usage", stdout);
    }

    [Fact]
    public async Task UnknownCommand_ReturnsExitCode2()
    {
        var (exitCode, _, stderr) = await RunDirect(["frobnicate"]);
        Assert.Equal(2, exitCode);
        Assert.Contains("unknown command", stderr);
    }

    [Fact]
    public async Task Check_OnCleanModule_ReturnsZeroAndReportsNoDiagnostics()
    {
        var (exitCode, stdout, _) = await RunWithTempFile(CleanSource, "check");
        Assert.Equal(0, exitCode);
        Assert.Contains("no diagnostics", stdout);
    }

    [Fact]
    public async Task Check_OnFileWithCheckerError_ReturnsOneAndPrintsDiagnosticWithCode()
    {
        var (exitCode, stdout, _) = await RunWithTempFile(SourceWithCheckerError, "check");
        Assert.Equal(1, exitCode);
        Assert.Contains("AOL3001", stdout);
        Assert.Contains("error", stdout);
    }

    [Fact]
    public async Task Check_OnMissingFile_ReturnsThreeAndPrintsToStderr()
    {
        var (exitCode, _, stderr) = await RunDirect(["check", "/no/such/file.aol"]);
        Assert.Equal(3, exitCode);
        Assert.Contains("file not found", stderr);
    }

    [Fact]
    public async Task Check_WithWrongArgumentCount_ReturnsExitCode2()
    {
        var (exitCode, _, _) = await RunDirect(["check"]);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public async Task Fmt_PrintsCanonicalFormToStdout()
    {
        var (exitCode, stdout, _) = await RunWithTempFile("module   m\ntype   X{a:Int}", "fmt");
        Assert.Equal(0, exitCode);
        Assert.Equal("module m\n\ntype X {\n  a: Int\n}\n", stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Fmt_OnFileThatDoesNotParse_ReturnsOneAndPrintsNothing()
    {
        var (exitCode, stdout, stderr) = await RunWithTempFile("module m\ntype X { a: }", "fmt");
        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("does not parse", stderr);
    }

    [Fact]
    public async Task Test_RunsDeclaredTestsAndReportsPassFail()
    {
        var (exitCode, stdout, _) = await RunWithTempFile(
            "module m\ntest \"ok\" { expect 1 + 1 == 2 }\ntest \"bad\" { expect 1 == 2 }", "test");
        Assert.Equal(1, exitCode);
        Assert.Contains("[PASS] ok", stdout);
        Assert.Contains("[FAIL] bad", stdout);
        Assert.Contains("1/2 passed", stdout);
    }

    [Fact]
    public async Task Test_OnModuleWithNoTests_ReportsSoAndReturnsZero()
    {
        var (exitCode, stdout, _) = await RunWithTempFile(CleanSource, "test");
        Assert.Equal(0, exitCode);
        Assert.Contains("no test declarations found", stdout);
    }

    [Fact]
    public async Task Build_OnCleanModule_PrintsCanonicalJsonToStdout()
    {
        var (exitCode, stdout, _) = await RunWithTempFile(CleanSource, "build");
        Assert.Equal(0, exitCode);
        Assert.Contains("\"ModuleName\":\"m\"", stdout);
        Assert.Contains("\"Kind\":\"type\"", stdout);
    }

    [Fact]
    public async Task Build_OnFileWithCheckerError_DoesNotProduceOutputAndReturnsOne()
    {
        var (exitCode, stdout, stderr) = await RunWithTempFile(SourceWithCheckerError, "build");
        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("build failed", stderr);
    }

    [Fact]
    public async Task Build_WithOutputFlag_WritesToFileInsteadOfStdout()
    {
        var outPath = Path.Combine(Path.GetTempPath(), $"aos-cli-test-out-{Guid.NewGuid():N}.json");
        try
        {
            var (exitCode, stdout, stderr) = await RunWithTempFile(CleanSource, "build", "-o", outPath);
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
    public async Task RunLocal_PublishesTheRecordedModelResponse()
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
            var (exitCode, stdout, stderr) = await RunWithTempFile(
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
            Assert.Contains("event 7 Execution.Completed", stdout);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public async Task RunLocal_SameExecutionReusesTheJournaledResponse()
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
            var first = await RunWithTempFile(
                source, store, "run", "--local", "--execution", execution, "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(0, first.ExitCode);
            Assert.Contains("a short summary", first.Stdout);

            File.WriteAllText(recording, "a different summary");
            var second = await RunWithTempFile(
                source, store, "run", "--local", "--execution", execution, "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(0, second.ExitCode);
            Assert.Contains("a short summary", second.Stdout);
            Assert.DoesNotContain("a different summary", second.Stdout);
            Assert.Contains("event 7 Execution.Completed", second.Stdout);
            Assert.DoesNotContain("event 8", second.Stdout);
            Assert.Equal(7, (await store.ExecutionEventsAsync(new ExecutionId(execution))).Count);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public async Task RunLocal_PolicyDenyStopsThePublish()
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
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, stdout, stderr) = await RunWithTempFile(
                source, store, "run", "--local", "--execution", "denied", "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(1, exitCode);
            Assert.Contains("Policy denies this action.", stderr);
            Assert.Contains("execution denied failed and cannot be resumed", stderr);
            Assert.Empty(stdout);
            Assert.Equal(ExecutionPhase.Failed, (await store.FindExecutionAsync(new ExecutionId("denied")))!.Phase);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public async Task RunLocal_AQualifiedAllowDoesNotBecomeABroadAllow()
    {
        // 'allow call WebSearch' allows less than 'allow call'. The kernel cannot check the
        // qualifier yet, so the rule must not be installed as 'allow call' (ADR-0005: never widen).
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "a short summary");
        const string source = """
            module demo.summarize

            capability Summarize(text: Text) -> Text { effects none }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                allow call WebSearch
                allow publish
              }
            }

            application SummarizeOnce {
              input text: Text
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """;
        try
        {
            var (exitCode, stdout, stderr) = await RunWithTempFile(
                source, "run", "--local", "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(1, exitCode);
            Assert.Contains("The agent has no allow rule for this action.", stderr);
            Assert.Empty(stdout);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public async Task RunLocal_WarnsAboutBudgetLimitsItDoesNotEnforce()
    {
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "a short summary");
        const string source = """
            module demo.summarize

            capability Summarize(text: Text) -> Text { effects none }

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
              budget { money <= 10 USD }
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """;
        try
        {
            var (exitCode, _, stderr) = await RunWithTempFile(
                source, "run", "--local", "--offering", "pinned-1", "--input", "hello world", "--recording", recording);
            Assert.Equal(0, exitCode);
            Assert.DoesNotContain("money <= 10 USD", stderr);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public async Task RunLocal_ModelCallBudgetStopsTheSecondCall()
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
            var (exitCode, stdout, stderr) = await RunWithTempFile(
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

    [Fact]
    public async Task RunLocal_MarketBriefRunsItsCitationGate()
    {
        var recording = Path.Combine(Path.GetTempPath(), $"aos-cli-test-rec-{Guid.NewGuid():N}.txt");
        File.WriteAllText(recording, "cited findings [c1].");
        // The gate runs for real: built-ins bound, Consistency calibrated, and a judge of another family (ADR-0044).
        var quality = Path.Combine(Path.GetTempPath(), $"aos-cli-test-quality-{Guid.NewGuid():N}.json");
        File.WriteAllText(quality, """
            {
              "evaluators": {
                "CitationCoverage": { "builtin": "citation-coverage" },
                "Readability": { "builtin": "max-length", "chars": 4000 }
              },
              "calibration": { "Consistency": { "agreementLowerBound": 0.9 } },
              "version": "test",
              "offerings": {
                "pinned-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
                "judge-1": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
              }
            }
            """);
        var judged = Path.Combine(Path.GetTempPath(), $"aos-cli-test-judge-{Guid.NewGuid():N}.json");
        File.WriteAllText(judged, """{"score": 0.9, "confidence": 0.9, "rationale": "Supported."}""");
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, stdout, stderr) = await RunDirect(
            [
                "run", "--local", MarketBriefPath(),
                "--offering", "pinned-1",
                "--input", "EU payments",
                "--recording", recording,
                "--recording", "judge-1=" + judged,
                "--quality", quality,
                "--execution", "market-brief",
            ], store);

            Assert.Equal(0, exitCode);
            Assert.DoesNotContain("money <= 10 USD", stderr);
            Assert.Contains("warning: budget limit 'wallTime <= deadline' is not enforced yet", stderr);
            Assert.DoesNotContain("run failed", stderr);
            Assert.Contains("work gather by Researcher", stdout);
            Assert.Contains("work compose by Writer", stdout);
            Assert.Equal(2, stdout.Split("cited findings").Length - 1);
            Assert.Contains("event 1 Execution.Started", stdout);
            // With no model price every reservation counts as spend, so the 80% warning is reached after the gate's judge.
            Assert.Contains("Budget.ThresholdReached", stdout);
            Assert.Contains("Agent.ProfileSwitched", stdout);
            // The gate records each criterion, the judge's call and its verdict before the brief is published.
            Assert.Contains("Quality.GateDecided", stdout);
            Assert.Contains("event 21 Execution.Completed", stdout);
            Assert.DoesNotContain("event 22", stdout);
            Assert.Contains("remediation step 'escalate model' is not run yet", stderr);
            Assert.Contains("has no --profile-offering", stderr);
            Assert.Equal(ExecutionPhase.Completed, (await store.FindExecutionAsync(new ExecutionId("market-brief")))!.Phase);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
            if (File.Exists(quality)) File.Delete(quality);
            if (File.Exists(judged)) File.Delete(judged);
        }
    }

    private static string MarketBriefPath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol");
    }
}
