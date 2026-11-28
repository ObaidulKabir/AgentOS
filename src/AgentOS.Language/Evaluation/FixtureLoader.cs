using System.Text.Json;

namespace AgentOS.Language.Evaluation;

/// <summary>Loads a JSON fixture file into this project's runtime value model (long/decimal/string/bool/null/List/Dictionary — see <see cref="Evaluator"/>), for <c>fixture("path.json")</c> in a <c>test</c> declaration (AOL §12.3).</summary>
public static class FixtureLoader
{
    public static object? LoadJson(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Fixture not found: {path}", path);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return Convert(doc.RootElement);
    }

    private static object? Convert(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Convert(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Select(Convert).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : (object)e.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        var kind => throw new NotSupportedException($"Unsupported JSON value kind {kind}"),
    };
}
