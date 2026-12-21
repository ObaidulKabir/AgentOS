using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentOS.Agent;
using AgentOS.Agent.Quality;

namespace AgentOS.Runtime.Services;

/// <summary>Measured agreement for one evaluator, decision rule and judge offering.</summary>
public sealed record CalibrationRecord(
    string Format, string Evaluator, string CriterionSha256, string JudgeOffering, string GoldSetSha256,
    DateTimeOffset MeasuredAt, int Samples, int Agreements, decimal AgreementLowerBound, string Mode)
{
    private const string Version = "aos-calibration/wilson95-v1";
    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        WriteIndented = true,
    };

    public static CalibrationRecord Create(
        GateCriterion criterion, string judge, string goldSetHash, DateTimeOffset measuredAt, int samples, int agreements, bool recorded) =>
        new(Version, criterion.Evaluator, Fingerprint(criterion), judge, goldSetHash, measuredAt, samples, agreements,
            LowerBound(samples, agreements), recorded ? "recorded" : "provider");

    /// <summary>The lower end of the two-sided 95% Wilson score interval for a binomial proportion.</summary>
    public static decimal LowerBound(int samples, int agreements)
    {
        if (samples <= 0 || agreements < 0 || agreements > samples)
            throw new ArgumentOutOfRangeException(nameof(agreements), "Expected zero or more agreements in a non-empty set.");

        const double z = 1.959963984540054;
        var p = (double)agreements / samples;
        var correction = z * z / samples;
        var halfWidth = z * Math.Sqrt((p * (1 - p) + correction / 4) / samples);
        var lower = Math.Max(0, (p + correction / 2 - halfWidth) / (1 + correction));
        return Math.Floor((decimal)lower * 100_000_000m) / 100_000_000m;
    }

    public static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Fingerprint(GateCriterion criterion) =>
        Fingerprint(((ModelEvaluation)criterion.Evaluation!).Rubric, criterion.Operator, criterion.Threshold, criterion.Arguments);

    internal static string Fingerprint(string rubric, string comparison, decimal threshold, IReadOnlyList<string> arguments) =>
        Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            rubric,
            comparison,
            threshold = threshold.ToString("G29", CultureInfo.InvariantCulture),
            arguments,
        })));

    public string ToJson() => JsonSerializer.Serialize(this, RecordJson);

    public static CalibrationRecord Read(string json, string evaluator)
    {
        CalibrationRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<CalibrationRecord>(json, RecordJson);
        }
        catch (JsonException)
        {
            record = null;
        }

        if (record is null || record.Format != Version || record.Evaluator != evaluator
            || string.IsNullOrWhiteSpace(record.JudgeOffering) || !IsHash(record.GoldSetSha256) || !IsHash(record.CriterionSha256)
            || record.MeasuredAt == default || record.Mode is not ("recorded" or "provider")
            || record.Samples <= 0 || record.Agreements < 0 || record.Agreements > record.Samples
            || LowerBound(record.Samples, record.Samples) < StandardLoop.MinimumAgreement
            || record.AgreementLowerBound != LowerBound(record.Samples, record.Agreements))
        {
            throw new QualitySetupException($"calibration of '{evaluator}' is not a valid aos calibrate record for that evaluator");
        }

        return record;
    }

    private static bool IsHash(string value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
