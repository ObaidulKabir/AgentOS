using System.Text.Json;
using System.Text.Json.Nodes;
using AgentOS.Runtime.Services;
using AgentOS.Tests;
using Xunit;

namespace AgentOS.Cli.Tests;

public sealed class CalibrateTests
{
    [Fact]
    public async Task RecordsAgreementAndProvenanceAndLoadsFromTheQualityFilesDirectory()
    {
        using var sample = new Sample(16);
        var (status, error) = await Run(sample.Args);
        Assert.True(status == 0, error);

        var reference = Path.Combine(sample.DirectoryPath, "quality.json");
        await File.WriteAllTextAsync(reference, """{"calibration":{"Consistency":"record.json"}}""");
        var record = (await QualitySetup.ReadAsync(reference)).Calibration["Consistency"];
        Assert.Equal("judge", record.JudgeOffering);
        Assert.Equal("recorded", record.Mode);
        Assert.Equal(CalibrationRecord.Hash(await File.ReadAllBytesAsync(sample.Gold)), record.GoldSetSha256);
        Assert.InRange(record.MeasuredAt, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        Assert.Equal(16, record.Agreements);
        Assert.Equal(0.80639231m, record.AgreementLowerBound);
    }

    [Fact]
    public async Task ASetWithFifteenPerfectLabelsCannotReachTheFloorAndWritesNothing()
    {
        using var sample = new Sample(15);
        File.Delete(sample.Answers); // sample size must be checked before accessing the judge
        var (status, error) = await Run(sample.Args);
        Assert.Equal(1, status);
        Assert.Contains("too small", error, StringComparison.Ordinal);
        Assert.False(File.Exists(sample.Record));
    }

    [Fact]
    public async Task IncorrectAndInconclusiveResponsesAreNotAgreementsAndDoNotQualifyTheRecord()
    {
        using var sample = new Sample(16);
        var answers = JsonNode.Parse(await File.ReadAllTextAsync(sample.Answers))!.AsArray();
        answers[0]!["score"] = 0.1m;
        answers[1]!["confidence"] = 0.1m;
        await File.WriteAllTextAsync(sample.Answers, answers.ToJsonString());

        var (status, error) = await Run(sample.Args);
        Assert.True(status == 0, error);
        var record = CalibrationRecord.Read(await File.ReadAllTextAsync(sample.Record), "Consistency");
        Assert.Equal(14, record.Agreements);
        Assert.True(record.AgreementLowerBound < 0.8m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRuntimeCommandRefusesHandWrittenCalibrationNumbers(bool inline)
    {
        using var sample = new Sample(16);
        var quality = Path.Combine(sample.DirectoryPath, "quality.json");
        await File.WriteAllTextAsync(sample.Record, """{"agreementLowerBound":0.99}""");
        await File.WriteAllTextAsync(quality, inline
            ? """{"calibration":{"Consistency":{"agreementLowerBound":0.99}}}"""
            : """{"calibration":{"Consistency":"record.json"}}""");
        var (status, error) = await Run(["run", "--local", CalibrationFixture.MarketBrief,
            "--offering", "brief", "--input", "Topic", "--recording", sample.Answers, "--quality", quality]);
        Assert.Equal(2, status);
        Assert.Contains("aos calibrate record", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LowerBoundMustAgreeWithTheMeasuredCounts()
    {
        using var sample = new Sample(16);
        var (status, error) = await Run(sample.Args);
        Assert.True(status == 0, error);
        var tampered = JsonNode.Parse(await File.ReadAllTextAsync(sample.Record))!;
        tampered["agreementLowerBound"] = 0.99m;
        Assert.Throws<QualitySetupException>(() => CalibrationRecord.Read(tampered.ToJsonString(), "Consistency"));
    }

    private static async Task<(int ExitCode, string Error)> Run(string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (await Cli.RunAsync(args, output, error), error.ToString());
    }

    private sealed class Sample : IDisposable
    {
        public Sample(int count)
        {
            DirectoryPath = Directory.CreateTempSubdirectory("aos-calibrate-").FullName;
            File.WriteAllText(Gold, JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new
            {
                subject = $"Draft {i}",
                inputs = new { findings = $"Finding {i}" },
                expectedPass = i % 2 == 0,
            })));
            File.WriteAllText(Answers, JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new
            {
                score = i % 2 == 0 ? 0.9m : 0.1m,
                confidence = 1m,
            })));
        }

        public string DirectoryPath { get; }
        public string Gold => Path.Combine(DirectoryPath, "gold.json");
        public string Answers => Path.Combine(DirectoryPath, "answers.json");
        public string Record => Path.Combine(DirectoryPath, "record.json");

        public string[] Args => ["calibrate", CalibrationFixture.MarketBrief, "--evaluator", "Consistency",
            "--gold", Gold, "--judge", "judge", "--recording", Answers, "-o", Record];

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
