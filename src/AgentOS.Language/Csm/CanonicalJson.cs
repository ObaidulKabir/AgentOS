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
        // CompiledModule.Nodes is declared as IReadOnlyList<CsmNode>: serializing the module in
        // one call would make System.Text.Json use that DECLARED base type for every element,
        // silently dropping every derived node kind's own fields (Fields, Parameters, Objectives,
        // ...) down to just Id/Kind/Name. Each node is serialized with its own runtime type
        // instead, which is what actually captures what Lowering produced.
        var nodesArray = new JsonArray();
        foreach (var n in module.Nodes)
        {
            var nodeJson = JsonSerializer.SerializeToNode(n, n.GetType(), SerializeOptions)
                ?? throw new InvalidOperationException($"Serializing node '{n.Id}' produced null");
            nodesArray.Add(nodeJson);
        }
        var root = new JsonObject
        {
            ["ModuleName"] = module.ModuleName,
            ["Nodes"] = nodesArray,
        };

        var sorted = SortKeysRecursively(root);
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
