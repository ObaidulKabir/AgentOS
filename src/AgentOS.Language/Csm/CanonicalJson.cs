using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Language.Csm;

/// <summary>
/// Canonical JSON serialization of the CSM (ADR-0011): "semantically equal specifications
/// serialize to identical bytes". This pass covers sorted object keys and a compact, fixed
/// writer configuration; normalizing number/quantity formatting is not implemented yet (plain
/// decimals and numbers serialize however <see cref="JsonSerializer"/> renders them by default).
/// </summary>
public static class CanonicalJson
{
    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    public static string Serialize(CompiledModule module)
    {
        var node = JsonSerializer.SerializeToNode(module, SerializeOptions)
            ?? throw new InvalidOperationException("Serializing a CompiledModule produced null");
        var sorted = SortKeysRecursively(node);
        return sorted.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static JsonNode SortKeysRecursively(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var sortedObj = new JsonObject();
                foreach (var key in obj.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    var value = obj[key];
                    sortedObj[key] = value is null ? null : SortKeysRecursively(value.DeepClone());
                }
                return sortedObj;
            }
            case JsonArray arr:
            {
                var sortedArr = new JsonArray();
                foreach (var item in arr)
                    sortedArr.Add(item is null ? null : SortKeysRecursively(item.DeepClone()));
                return sortedArr;
            }
            default:
                return node.DeepClone();
        }
    }
}
