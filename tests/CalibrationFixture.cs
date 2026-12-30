using System.Text.Json.Nodes;
using AgentOS.Abstractions;
using AgentOS.Agent.Quality;
using AgentOS.Runtime.Services;

namespace AgentOS.Tests;

/// <summary>Only for scripted judges in tests; these counts do not measure a real evaluator.</summary>
internal static class CalibrationFixture
{
    public static string MarketBrief => Sample("MarketBrief", "MarketBrief.aol");

    public static string Sample(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentOS.slnx")))
            root = root.Parent;
        return Path.Combine([(root ?? throw new InvalidOperationException("Repository root not found.")).FullName, "samples", .. parts]);
    }

    public static CalibrationRecord Record(string source, string evaluator, string offering)
    {
        var compiled = Deployment.Compile(source, new TenantId("local"), new Principal(new PrincipalId("aos-local"), CommandOrigin.System), []);
        var criterion = compiled.Deployment!.Contracts.SelectMany(contract => contract.Criteria)
            .First(candidate => candidate.Evaluator == evaluator && candidate.Evaluation is ModelEvaluation);
        return CalibrationRecord.Create(criterion, offering, CalibrationRecord.Hash("synthetic test fixture"u8),
            DateTimeOffset.UnixEpoch, samples: 40, agreements: 40, recorded: true);
    }

    public static string WriteQuality(string path, string json, string source, string evaluator, string offering)
    {
        var recordPath = path + ".calibration.json";
        var quality = JsonNode.Parse(json)!.AsObject();
        quality["calibration"] = new JsonObject { [evaluator] = Path.GetFileName(recordPath) };
        File.WriteAllText(recordPath, Record(source, evaluator, offering).ToJson());
        File.WriteAllText(path, quality.ToJsonString());
        return recordPath;
    }
}
