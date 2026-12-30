using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Cli.Tests;

/// <summary>The Release Notes sample: an outcome contract with built-in checks only, run from its recorded answers with its own files (ADR-0063).</summary>
public class ReleaseNotesTests
{
    private static readonly string Folder = AgentOS.Tests.CalibrationFixture.Sample("ReleaseNotes");

    [Fact]
    public async Task Check_HasNoDiagnostics()
    {
        var (exitCode, stdout, _) = await Run(["check", Path.Combine(Folder, "ReleaseNotes.aol")]);

        Assert.Equal(0, exitCode);
        Assert.Contains("no diagnostics", stdout);
    }

    [Fact]
    public async Task TheNotesAreAcceptedWithoutAModelJudgeOrACalibrationRecord()
    {
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await RunSample("recorded-turns.json", store);

        Assert.True(exitCode == 0, stderr);
        Assert.DoesNotContain("warning", stderr);
        var state = (await store.FindExecutionAsync(new ExecutionId("notes")))!;
        Assert.Equal((ExecutionPhase.Completed, OutcomeAcceptance.Accepted), (state.Phase, state.Acceptance));
        Assert.Equal(["select", "write"], state.ModelCalls.Select(call => call.WorkItemName));
        AssertTheReadmeShows(stdout[stdout.IndexOf("acceptance ", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task AnInventedChangePassesEveryStepAndIsRejectedAgainstTheOriginalList()
    {
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await RunSample("recorded-turns-invented-change.json", store);

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        var state = (await store.FindExecutionAsync(new ExecutionId("notes")))!;
        Assert.True(state.GateVerdictOf("write", 1)!.Passed);
        Assert.Equal((ExecutionPhase.Failed, OutcomeAcceptance.Rejected), (state.Phase, state.Acceptance));
        var report = stderr.IndexOf("aos: acceptance ", StringComparison.Ordinal);
        AssertTheReadmeShows(stderr[report..stderr.IndexOf("aos: run failed", StringComparison.Ordinal)]);
        // The finished work comes first, and the reason last.
        Assert.True(stderr.IndexOf("aos: work 'write' finished:", StringComparison.Ordinal) < report);
        Assert.Contains("aos: run failed — The outcome 'notes' did not pass its contract MatchesTheChanges. Not passed: CitesOriginal.", stderr[report..]);
    }

    private static void AssertTheReadmeShows(string printed)
    {
        static string Lines(string text) => text.ReplaceLineEndings("\n").Trim();
        Assert.Contains("```text\n" + Lines(printed) + "\n```", Lines(File.ReadAllText(Path.Combine(Folder, "README.md"))), StringComparison.Ordinal);
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunSample(string turns, IExecutionStore store)
    {
        var run = Path.Combine(Folder, "run");
        return Run(
            ["run", "--local", Path.Combine(Folder, "ReleaseNotes.aol"), "--offering", "writer-model", "--input-file", Path.Combine(run, "changes.txt"),
                "--turns", Path.Combine(run, turns), "--quality", Path.Combine(run, "quality.json"), "--execution", "notes"], store);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] args, IExecutionStore? store = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await Cli.RunAsync(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
