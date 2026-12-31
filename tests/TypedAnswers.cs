using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentOS.Gateways.Inference;

namespace AgentOS.Tests;

/// <summary>Answers that fit Market Brief's declared types, made from the sentences a test is about (ADR-0065).</summary>
internal static class TypedAnswers
{
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Findings whose claims are <paramref name="statements"/>, numbered from [c1]. The type needs three, so the rest are filled in.</summary>
    public static string Findings(params string[] statements) => JsonSerializer.Serialize(new
    {
        topic = "EU payments",
        claims = Enumerable.Range(0, Math.Max(3, statements.Length)).Select(index => new
        {
            id = $"[c{index + 1}]",
            statement = index < statements.Length ? statements[index] : "Nothing more was found.",
            sources = new[] { "https://example.test/" + (index + 1) },
            confidence = 0.9m,
        }),
    }, Plain);

    /// <summary>A brief with <paramref name="sections"/>.</summary>
    public static string Brief(params string[] sections) => JsonSerializer.Serialize(new { title = "EU payments", sections }, Plain);

    /// <summary>
    /// One answer for every work item of Market Brief, as a recording gives it: findings and a brief at once. Each type drops the fields
    /// it does not have.
    /// </summary>
    public static string Both(string text)
    {
        var both = JsonNode.Parse(Findings(text))!.AsObject();
        both["title"] = "EU payments";
        both["sections"] = new JsonArray(text);
        return both.ToJsonString(Plain);
    }

    /// <summary>What a model that does as it is told answers: a value of the type its instruction asks for, holding <paramref name="text"/>.</summary>
    public static string For(InferenceRequest request, string text) =>
        request.Instruction.Contains("a value of the type ResearchFindings:", StringComparison.Ordinal) ? Findings(text)
        : request.Instruction.Contains("a value of the type Brief:", StringComparison.Ordinal) ? Brief(text)
        : text;
}
