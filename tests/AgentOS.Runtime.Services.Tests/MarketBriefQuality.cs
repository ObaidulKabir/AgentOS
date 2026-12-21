using AgentOS.Tests;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// A quality setup that lets Market Brief's gate run in tests (ADR-0044): its deterministic evaluators bound to built-ins, a
/// calibration record for its model evaluator, and a judge offering of another model family than the pinned producer.
/// </summary>
internal static class MarketBriefQuality
{
    public const string JudgeOffering = "judge-1";

    /// <summary>A confident, passing answer from the Consistency judge.</summary>
    public const string JudgeAnswer = """{"score": 0.9, "confidence": 0.9, "rationale": "Every sentence is supported by the findings."}""";

    public const string SetupJson = """
        {
          "evaluators": {
            "CitationCoverage": { "builtin": "citation-coverage" },
            "Readability": { "builtin": "max-length", "chars": 4000 }
          },
          "calibration": { "Consistency": "consistency.calibration.json" },
          "version": "test",
          "offerings": {
            "pinned-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
            "fast-1": { "modelFamily": "acme", "tier": "standard", "contextWindow": 200000 },
            "judge-1": { "modelFamily": "other", "tier": "advanced", "contextWindow": 200000 }
          }
        }
        """;

    public static QualitySetup Setup { get; } = Parse(SetupJson);

    public static QualitySetup Parse(string json) => QualitySetup.Parse(json,
        _ => CalibrationFixture.Record(File.ReadAllText(CalibrationFixture.MarketBrief), "Consistency", JudgeOffering).ToJson());

    /// <summary>True for a gate's model evaluation, whose journal name is "&lt;item&gt;#gate:&lt;criterion&gt;:&lt;draft&gt;".</summary>
    public static bool IsJudgeCall(string workItemName) => workItemName.Contains("#gate:", StringComparison.Ordinal);
}
