using System.Text;
using AgentOS.Abstractions;
using AgentOS.Cli;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Cli.Tests;

/// <summary>
/// Tests for <c>aos run --local --input-file</c> (AOS-REQ-RUN-INPUT-FILE AC-1 to AC-5; AOS-W-RUN-INPUT-FILE).
/// </summary>
public class RunInputFileTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "aos-input-file-" + Guid.NewGuid().ToString("n"));
    private readonly string _aolPath;
    private readonly string _recordingPath;

    private const string SummarizeAol = """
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

    public RunInputFileTests()
    {
        Directory.CreateDirectory(_tempDir);
        _aolPath = Path.Combine(_tempDir, "summarize.aol");
        _recordingPath = Path.Combine(_tempDir, "pinned.txt");
        File.WriteAllText(_aolPath, SummarizeAol, new UTF8Encoding(false));
        File.WriteAllText(_recordingPath, "a short summary", new UTF8Encoding(false));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC1_InputFilePreservesQuotesLineBreaksAndBanglaTextWithOrWithoutBom(bool includeBom)
    {
        const string expected = "Line 1 with \"double quotes\" and 'single'\r\nLine 2 unix\nবাংলা পাঠ্য — Agent4World\r\n";
        var inputPath = Path.Combine(_tempDir, includeBom ? "with-bom.txt" : "no-bom.txt");
        File.WriteAllText(inputPath, expected, new UTF8Encoding(encoderShouldEmitUTF8Identifier: includeBom));

        var store = new InMemoryExecutionStore();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var execId = includeBom ? "exec-ac1-bom" : "exec-ac1-nobom";

        var code = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", inputPath, "--recording", _recordingPath, "--execution", execId],
            stdout, stderr, store);

        Assert.Equal(0, code);
        Assert.Contains("Execution.Completed", stdout.ToString());
        var state = await store.FindExecutionAsync(new ExecutionId(execId));
        Assert.NotNull(state);
        Assert.Equal(expected, state!.Input);
        Assert.DoesNotContain('\uFEFF', state.Input);
    }

    [Fact]
    public async Task AC2_Long200kCharacterInputFileStartsAndReachesModelCallIntact()
    {
        var expected = new string('x', 199_990) + "END-200000";
        Assert.Equal(200_000, expected.Length);
        var inputPath = Path.Combine(_tempDir, "long-200k.txt");
        File.WriteAllText(inputPath, expected, new UTF8Encoding(false));

        // 1. CLI run starts and stores the full 200,000-character input.
        var store = new InMemoryExecutionStore();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", inputPath, "--recording", _recordingPath, "--execution", "exec-ac2"],
            stdout, stderr, store);

        Assert.Equal(0, code);
        var state = await store.FindExecutionAsync(new ExecutionId("exec-ac2"));
        Assert.NotNull(state);
        Assert.Equal(200_000, state!.Input.Length);
        Assert.Equal(expected, state.Input);

        // 2. Verify the inference gateway receives the entire 200,000-character input unchanged.
        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var compiled = Deployment.Compile(SummarizeAol, new TenantId("local"), host, callers: []);
        Assert.Null(compiled.Error);
        var gateway = new CapturingInferenceGateway();
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), compiled.Deployment!.Catalog);
        var run = await new LocalWorkRunner(pipeline, gateway).RunPlanAsync(
            compiled.Deployment.Tenant,
            compiled.Deployment.Host,
            new ExecutionId("exec-ac2-gw"),
            new CorrelationId("exec-ac2-gw"),
            compiled.Deployment.PlanWith("pinned-1"),
            expected);
        Assert.True(run.Completed);
        Assert.Single(gateway.Requests);
        Assert.Equal(200_000, gateway.Requests[0].InputText.Length);
        Assert.Equal(expected, gateway.Requests[0].InputText);
    }

    [Fact]
    public async Task AC3_MissingFileDirectoryUnreadableAndInvalidUtf8FailWithoutStartingExecution()
    {
        var store = new InMemoryExecutionStore();

        // Missing file
        var missingPath = Path.Combine(_tempDir, "does-not-exist.txt");
        var stderr = new StringWriter();
        var code = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", missingPath, "--recording", _recordingPath, "--execution", "exec-missing"],
            new StringWriter(), stderr, store);
        Assert.NotEqual(0, code);
        Assert.Contains(missingPath, stderr.ToString());
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-missing")));

        // Directory instead of file
        stderr = new StringWriter();
        code = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", _tempDir, "--recording", _recordingPath, "--execution", "exec-dir"],
            new StringWriter(), stderr, store);
        Assert.NotEqual(0, code);
        Assert.Contains(_tempDir, stderr.ToString());
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-dir")));

        // Invalid UTF-8 bytes
        var badUtf8Path = Path.Combine(_tempDir, "invalid-utf8.bin");
        File.WriteAllBytes(badUtf8Path, [0xFF, 0xFE, 0x80, 0x81]);
        stderr = new StringWriter();
        code = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", badUtf8Path, "--recording", _recordingPath, "--execution", "exec-badutf8"],
            new StringWriter(), stderr, store);
        Assert.NotEqual(0, code);
        Assert.Contains(badUtf8Path, stderr.ToString());
        Assert.Contains("UTF-8", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-badutf8")));

        // Unreadable file (exclusive lock)
        var lockedPath = Path.Combine(_tempDir, "locked.txt");
        File.WriteAllText(lockedPath, "secret");
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stderr = new StringWriter();
            code = await Cli.RunAsync(
                ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", lockedPath, "--recording", _recordingPath, "--execution", "exec-locked"],
                new StringWriter(), stderr, store);
            Assert.NotEqual(0, code);
            Assert.Contains(lockedPath, stderr.ToString());
            Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-locked")));
        }
    }

    [Fact]
    public async Task AC4_BothInputOptionsOrNeitherAreRefusedNamingBothAndNothingStarts()
    {
        var inputPath = Path.Combine(_tempDir, "ok.txt");
        File.WriteAllText(inputPath, "hello");
        var store = new InMemoryExecutionStore();

        // Both --input and --input-file
        var stderrBoth = new StringWriter();
        var codeBoth = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input", "hello", "--input-file", inputPath, "--recording", _recordingPath, "--execution", "exec-both"],
            new StringWriter(), stderrBoth, store);
        Assert.Equal(2, codeBoth);
        Assert.Contains("--input", stderrBoth.ToString());
        Assert.Contains("--input-file", stderrBoth.ToString());
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-both")));

        // Neither --input nor --input-file
        var stderrNeither = new StringWriter();
        var codeNeither = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--recording", _recordingPath, "--execution", "exec-neither"],
            new StringWriter(), stderrNeither, store);
        Assert.Equal(2, codeNeither);
        Assert.Contains("--input", stderrNeither.ToString());
        Assert.Contains("--input-file", stderrNeither.ToString());
        Assert.Null(await store.FindExecutionAsync(new ExecutionId("exec-neither")));
    }

    [Fact]
    public async Task AC5_HelpAndGuideDescribeInputFileAndUseItForSummarizing()
    {
        var stdout = new StringWriter();
        var code = await Cli.RunAsync(["--help"], stdout, new StringWriter());
        Assert.Equal(0, code);
        Assert.Contains("--input-file", stdout.ToString());

        var repoRoot = FindRepoRoot();
        var guide = File.ReadAllText(Path.Combine(repoRoot, "docs", "language", "aol-guide.md"));
        Assert.Contains("--input-file", guide);
        Assert.Contains("summarize.aol", guide);
    }

    [Fact]
    public async Task ResumingWithExecutionPreservesOriginalInputLikeDashDashInput()
    {
        var firstFile = Path.Combine(_tempDir, "first.txt");
        var secondFile = Path.Combine(_tempDir, "second.txt");
        File.WriteAllText(firstFile, "first document");
        File.WriteAllText(secondFile, "second document");
        var store = new InMemoryExecutionStore();

        var firstCode = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", firstFile, "--recording", _recordingPath, "--execution", "exec-resume"],
            new StringWriter(), new StringWriter(), store);
        Assert.Equal(0, firstCode);

        var secondCode = await Cli.RunAsync(
            ["run", "--local", _aolPath, "--offering", "pinned-1", "--input-file", secondFile, "--recording", _recordingPath, "--execution", "exec-resume"],
            new StringWriter(), new StringWriter(), store);
        Assert.Equal(0, secondCode);

        var state = await store.FindExecutionAsync(new ExecutionId("exec-resume"));
        Assert.Equal("first document", state!.Input);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "language", "aol-guide.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    private sealed class CapturingInferenceGateway : IInferenceGateway
    {
        public List<InferenceRequest> Requests { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new InferenceResponse(request.OfferingId, "a short summary"));
        }
    }
}
