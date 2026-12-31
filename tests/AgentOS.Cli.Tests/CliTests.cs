using System.IO.Compression;
using System.Text;
using AgentOS.Abstractions;
using AgentOS.Compiler.Packaging;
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
    public async Task Build_WithCsm_PrintsCanonicalJsonToStdout()
    {
        var (exitCode, stdout, _) = await RunWithTempFile(CleanSource, "build", "--csm");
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
    public async Task Build_WithCsmAndOutputFlag_WritesTheCsmToFileInsteadOfStdout()
    {
        var outPath = Path.Combine(Path.GetTempPath(), $"aos-cli-test-out-{Guid.NewGuid():N}.json");
        try
        {
            var (exitCode, stdout, stderr) = await RunWithTempFile(CleanSource, "build", "--csm", "-o", outPath);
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
    public async Task RunLocal_StopsBeforeAnythingRunsWhenARuleAboutToolsWouldNotProtect()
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
                allow tools
                deny tools with effects write.*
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
            Assert.Contains("run failed — autonomy rule 'deny tools with effects write . *' of agent 'Summarizer' cannot be enforced", stderr);
            Assert.Empty(stdout);
        }
        finally
        {
            if (File.Exists(recording)) File.Delete(recording);
        }
    }

    [Fact]
    public async Task RunLocal_AQualifiedAllowDoesNotBecomeABroadAllow()
    {
        // 'allow call WebSearch' allows one tool. It must not allow the model call that a bare
        // 'allow call' does (ADR-0005: never widen).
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
        using var run = new MarketBriefRun();
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await RunDirect(run.Args(MarketBriefPath()), store);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("money <= 10 USD", stderr);
        Assert.DoesNotContain("wallTime", stderr);
        Assert.Contains("event 2 Timer.Set", stdout);
        Assert.DoesNotContain("run failed", stderr);
        Assert.Contains("work gather by Researcher", stdout);
        Assert.Contains("work compose by Writer", stdout);
        // Each result is printed as text, not as the JSON that was published.
        Assert.Equal(2, stdout.Split("\ncited findings [c1].").Length - 1);
        Assert.DoesNotContain("\"sections\"", stdout);
        Assert.EndsWith(string.Join(Environment.NewLine, "acceptance NotEvaluated", "outcome brief is compose version 1", ""), stdout, StringComparison.Ordinal);
        Assert.Contains("event 1 Execution.Started", stdout);
        // With no model price every reservation counts as spend, so the 80% warning is reached after the gate's judge.
        Assert.Contains("Budget.ThresholdReached", stdout);
        Assert.Contains("Agent.ProfileSwitched", stdout);
        // The gate records each criterion, the judge's call and its verdict before the brief is published.
        Assert.Contains("Quality.GateDecided", stdout);
        Assert.Contains("event 24 Execution.Completed", stdout);
        Assert.DoesNotContain("event 25", stdout);
        Assert.Contains("remediation step 'escalate model' is not run yet", stderr);
        Assert.Contains("has no --profile-offering", stderr);
        Assert.Equal(ExecutionPhase.Completed, (await store.FindExecutionAsync(new ExecutionId("market-brief")))!.Phase);
    }

    [Theory]
    [InlineData(">= 0.6", 0)]
    [InlineData("< 0.6", 1)]
    public async Task RunLocal_JudgesTheOutcomeAfterTheWork(string rule, int expected)
    {
        using var run = new MarketBriefRun();
        using var folder = new TempFolder();
        var source = Path.Combine(folder.Path, "MarketBrief.aol");
        File.WriteAllText(source, File.ReadAllText(MarketBriefPath())
            .Replace("application MarketBrief {", $"contract ReadsWell() for Brief {{ require Readability(subject) {rule} }}\n\napplication MarketBrief {{", StringComparison.Ordinal)
            .Replace("outcome brief = compose.output", "outcome brief = compose.output accept ReadsWell()", StringComparison.Ordinal));
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await RunDirect(run.Args(source), store);

        var state = (await store.FindExecutionAsync(new ExecutionId("market-brief")))!;
        Assert.True(state.GateVerdictOf("compose", 1)!.Passed);
        Assert.Equal(expected, exitCode);
        if (expected == 0)
        {
            Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted), (state.Phase, state.Acceptance));
            Assert.Contains("work compose by Writer", stdout);
            return;
        }

        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Rejected), (state.Phase, state.Acceptance));
        Assert.Contains("aos: run failed — The outcome 'brief' did not pass its contract ReadsWell. Not passed: Readability.", stderr);
        // The paid work is still shown.
        Assert.Contains("aos: work 'compose' finished:", stderr);
    }

    [Fact]
    public async Task Build_WritesAPackageThatOpens()
    {
        using var folder = new TempFolder();
        var package = Path.Combine(folder.Path, "brief.aopkg");

        var (exitCode, stdout, stderr) = await RunDirect(["build", MarketBriefPath(), "-o", package, "--version", "1.2.0"]);

        Assert.Equal(0, exitCode);
        Assert.Empty(stdout);
        Assert.Contains($"wrote {package}: acme.research.brief 1.2.0, package sha256:", stderr);
        await using var stream = File.OpenRead(package);
        var opened = ApplicationPackage.Open(stream);
        Assert.Equal("1.2.0", opened.Manifest.Version);
        Assert.Equal("MarketBrief", opened.Manifest.Entry);
        Assert.Contains($"package {opened.Identity}", stderr);
    }

    [Fact]
    public async Task Build_RefusesAVersionThatIsNotSemantic()
    {
        var (exitCode, _, stderr) = await RunDirect(["build", MarketBriefPath(), "--version", "1.2"]);

        Assert.Equal(2, exitCode);
        Assert.Contains("--version needs a semantic version", stderr);
    }

    [Fact]
    public async Task Build_OfAModuleWithoutAnApplication_WritesNoPackageAndSaysWhy()
    {
        using var folder = new TempFolder();
        var package = Path.Combine(folder.Path, "m.aopkg");

        var (exitCode, _, stderr) = await RunWithTempFile(CleanSource, "build", "-o", package);

        Assert.Equal(1, exitCode);
        Assert.Contains("declares no application", stderr);
        Assert.False(File.Exists(package));
    }

    [Fact]
    public async Task RunLocal_APackageRunsTheSamePlanAsItsSource()
    {
        using var run = new MarketBriefRun();
        // A clean host: the package alone, in a folder without the sources it was built from.
        using var host = new TempFolder();
        var package = Path.Combine(host.Path, "acme.research.brief.aopkg");
        Assert.Equal(0, (await RunDirect(["build", MarketBriefPath(), "-o", package])).ExitCode);
        var fromSource = new InMemoryExecutionStore();
        var fromPackage = new InMemoryExecutionStore();

        var source = await RunDirect(run.Args(MarketBriefPath()), fromSource);
        var packaged = await RunDirect(run.Args(package), fromPackage);

        Assert.Equal(0, source.ExitCode);
        Assert.Equal(0, packaged.ExitCode);
        Assert.Contains("running acme.research.brief 0.0.0-dev, package sha256:", packaged.Stderr);
        Assert.Equal(source.Stdout, packaged.Stdout);
        var id = new ExecutionId("market-brief");
        Assert.Equal(
            (await fromSource.ExecutionEventsAsync(id)).Select(happened => happened.Type),
            (await fromPackage.ExecutionEventsAsync(id)).Select(happened => happened.Type));
    }

    [Fact]
    public async Task RunLocal_AnAlteredPackageIsRefusedBeforeAnythingRuns()
    {
        using var run = new MarketBriefRun();
        using var host = new TempFolder();
        var package = Path.Combine(host.Path, "acme.research.brief.aopkg");
        Assert.Equal(0, (await RunDirect(["build", MarketBriefPath(), "-o", package])).ExitCode);
        using (var archive = ZipFile.Open(package, ZipArchiveMode.Update))
        {
            // Raise an agent's spend limit after the package was built.
            var entry = archive.GetEntry("csm.json")!;
            string csm;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                csm = reader.ReadToEnd();
            }

            // Canonical JSON escapes '<', so the limit is written as \u003C= in the CSM.
            const string Limit = "spend \\u003C= 2 USD";
            Assert.Contains(Limit, csm);
            entry.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("csm.json").Open(), new UTF8Encoding(false));
            writer.Write(csm.Replace(Limit, "spend \\u003C= 200 USD", StringComparison.Ordinal));
        }

        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await RunDirect(run.Args(package), store);

        Assert.Equal(1, exitCode);
        Assert.Contains("package refused — entry 'csm.json' does not match the lock", stderr);
        Assert.Empty(stdout);
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("market-brief")));
    }

    /// <summary>The recorded answers, quality setup and arguments every Market Brief run here shares (ADR-0044).</summary>
    private sealed class MarketBriefRun : IDisposable
    {
        private readonly TempFolder _folder = new();

        public MarketBriefRun()
        {
            File.WriteAllText(Recording, AgentOS.Tests.TypedAnswers.Both("cited findings [c1]."));
            // The gate runs for real: built-ins bound, Consistency calibrated, and a judge of another family.
            AgentOS.Tests.CalibrationFixture.WriteQuality(Quality, """
                {
                  "evaluators": {
                    "CitationCoverage": { "builtin": "citation-coverage" },
                    "Readability": { "builtin": "max-length", "chars": 4000 }
                  },
                  "version": "test",
                  "offerings": {
                    "pinned-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
                    "judge-1": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
                  }
                }
                """, File.ReadAllText(AgentOS.Tests.CalibrationFixture.MarketBrief), "Consistency", "judge-1");
            File.WriteAllText(Judged, """{"score": 0.9, "confidence": 0.9, "rationale": "Supported."}""");
        }

        private string Recording => Path.Combine(_folder.Path, "recording.txt");

        private string Quality => Path.Combine(_folder.Path, "quality.json");

        private string Judged => Path.Combine(_folder.Path, "judge.json");

        public string[] Args(string file) =>
        [
            "run", "--local", file,
            "--offering", "pinned-1",
            "--input", "EU payments",
            "--recording", Recording,
            "--recording", "judge-1=" + Judged,
            "--quality", Quality,
            "--execution", "market-brief",
        ];

        public void Dispose() => _folder.Dispose();
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder() => Directory.CreateDirectory(Path);

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"aos-cli-test-{Guid.NewGuid():N}");

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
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
