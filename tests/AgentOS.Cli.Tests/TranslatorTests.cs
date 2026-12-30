using AgentOS.Abstractions;
using AgentOS.Kernel.State;
using Xunit;

namespace AgentOS.Cli.Tests;

/// <summary>The Translator sample, run from its recorded answers.</summary>
public class TranslatorTests
{
    private const string Bangla = "সভা সকাল ১০টায় শুরু হবে। অনুগ্রহ করে দেরি করবেন না।";

    [Fact]
    public async Task Check_HasNoDiagnosticsAndItsOwnTestPasses()
    {
        var check = await Run(["check", Sample("Translator.aol")]);
        var test = await Run(["test", Sample("Translator.aol")]);

        Assert.Equal(0, check.ExitCode);
        Assert.Contains("no diagnostics", check.Stdout);
        Assert.Contains("1/1 passed", test.Stdout);
    }

    [Fact]
    public async Task TheBanglaIsPublishedAfterAnIndependentJudgePassesIt()
    {
        var store = new InMemoryExecutionStore();

        var (exitCode, stdout, stderr) = await RunSample(Sample("run", "recorded-turns.json"), store);

        Assert.True(exitCode == 0, stderr);
        Assert.DoesNotContain("warning", stderr);
        Assert.Matches(@"aos: time: read by translator: \d+\.\d s", stderr);
        Assert.Matches(@"aos: time: translate#gate:Accuracy:1 by judge: \d+\.\d s", stderr);
        // run/translate.ps1 finds the translation between these lines.
        Assert.Contains(
            string.Join(Environment.NewLine, "work translate by Translator", "offering translator", Bangla, "event 1 Execution.Started"), stdout);
        Assert.EndsWith(string.Join(Environment.NewLine, "acceptance NotEvaluated", "outcome translation is translate version 1", ""), stdout, StringComparison.Ordinal);
        var state = (await store.FindExecutionAsync(new ExecutionId("bangla")))!;
        Assert.True(state.GateVerdictOf("translate", 1)!.Passed);
        Assert.All(state.VerdictsOf("translate", 1), verdict => Assert.True(verdict.Passed, verdict.Criterion));
        Assert.Equal("judge", Assert.Single(state.ModelCalls, call => call.WorkItemName == "translate#gate:Accuracy:1").OfferingId);
    }

    [Fact]
    public async Task ATranslationTheJudgeRefusesIsNotPublished()
    {
        var turns = Path.Combine(Path.GetTempPath(), $"aos-translator-{Guid.NewGuid():N}.json");
        File.WriteAllText(turns, File.ReadAllText(Sample("run", "recorded-turns.json")).Replace("0.95", "0.4", StringComparison.Ordinal));
        var store = new InMemoryExecutionStore();
        try
        {
            var (exitCode, stdout, stderr) = await RunSample(turns, store);

            Assert.Equal(1, exitCode);
            Assert.Empty(stdout);
            Assert.Contains("quality check 'Accuracy': Failed", stderr);
            Assert.Null((await store.FindExecutionAsync(new ExecutionId("bangla")))!.LatestArtifact("translate"));
        }
        finally
        {
            File.Delete(turns);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunSample(string turns, InMemoryExecutionStore store)
    {
        var source = Sample("Translator.aol");
        var quality = Path.Combine(Path.GetTempPath(), $"aos-translator-quality-{Guid.NewGuid():N}.json");
        var calibration = AgentOS.Tests.CalibrationFixture.WriteQuality(quality,
            File.ReadAllText(Sample("run", "quality.example.json")), File.ReadAllText(source), "Accuracy", "judge");
        try
        {
            return await Run(
                ["run", "--local", source, "--offering", "translator", "--input", "The meeting starts at 10 a.m. Please do not be late.",
                    "--turns", turns, "--quality", quality, "--execution", "bangla"], store);
        }
        finally
        {
            File.Delete(quality);
            File.Delete(calibration);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Run(string[] args, IExecutionStore? store = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await Cli.RunAsync(args, stdout, stderr, store);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string Sample(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine([dir!, "samples", "Translator", .. parts]);
    }
}
