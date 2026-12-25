using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentOS.Language.Csm;

/// <summary>
/// The CSM's schema version (ADR-0045). A package's lock pins it, and a host reads only the versions it knows.
/// A change to the shape of any CSM node needs a new version, which a reader then refuses or migrates.
/// </summary>
public static class CsmSchema
{
    public const string Version = "csm/1";
}

/// <summary>Canonical CSM text that does not read as <see cref="CsmSchema.Version"/>.</summary>
public sealed class CsmFormatException(string message) : Exception(message);

/// <summary>
/// Reads canonical CSM JSON back into a <see cref="CompiledModule"/>: the inverse of <see cref="CanonicalJson.Serialize"/>
/// (ADR-0045), so a host can run an application from its package without a compiler. It is strict: an unknown node kind,
/// an unknown or missing field, two nodes with one id, or text that does not serialize back to itself is refused, never
/// read as something close to it.
/// </summary>
public static class CsmReader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>Every node kind <see cref="CsmSchema.Version"/> defines, and the type it reads as.</summary>
    public static IReadOnlyDictionary<string, Type> NodeKinds { get; } = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["type"] = typeof(DataTypeCsm),
        ["artifact"] = typeof(ArtifactTypeCsm),
        ["enum"] = typeof(EnumTypeCsm),
        ["union"] = typeof(UnionTypeCsm),
        ["capability"] = typeof(CapabilityCsm),
        ["evaluator"] = typeof(EvaluatorCsm),
        ["contract"] = typeof(ContractCsm),
        ["agent"] = typeof(AgentDefinitionCsm),
        ["workspace"] = typeof(WorkspaceCsm),
        ["command"] = typeof(CommandCsm),
        ["application"] = typeof(ApplicationVersionCsm),
    };

    /// <exception cref="CsmFormatException">The text is not canonical <see cref="CsmSchema.Version"/>; the message says why.</exception>
    public static CompiledModule Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new CsmFormatException($"it is not JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new CsmFormatException("it is not a JSON object");
            }

            foreach (var field in root.EnumerateObject())
            {
                if (field.Name is not ("ModuleName" or "Nodes"))
                {
                    throw new CsmFormatException($"it has the field '{field.Name}', which {CsmSchema.Version} does not define");
                }
            }

            if (!root.TryGetProperty("ModuleName", out var name) || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
            {
                throw new CsmFormatException("it has no module name");
            }

            if (!root.TryGetProperty("Nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            {
                throw new CsmFormatException("it has no list of nodes");
            }

            var read = new List<CsmNode>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in nodes.EnumerateArray())
            {
                var node = Node(element, read.Count);
                if (!ids.Add(node.Id))
                {
                    throw new CsmFormatException($"two nodes have the id '{node.Id}'");
                }

                read.Add(node);
            }

            var module = new CompiledModule(name.GetString()!, read);

            // The round trip is what keeps the reader honest: a field it dropped or defaulted would serialize differently.
            if (!string.Equals(CanonicalJson.Serialize(module), json, StringComparison.Ordinal))
            {
                throw new CsmFormatException("it is not in canonical form: it does not serialize back to the same text");
            }

            return module;
        }
    }

    private static CsmNode Node(JsonElement element, int index)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("Kind", out var kind) || kind.ValueKind != JsonValueKind.String)
        {
            throw new CsmFormatException($"node {index} has no kind");
        }

        if (!NodeKinds.TryGetValue(kind.GetString()!, out var type))
        {
            throw new CsmFormatException($"node {index} has the kind '{kind.GetString()}', which {CsmSchema.Version} does not define");
        }

        try
        {
            return (CsmNode)(element.Deserialize(type, Options) ?? throw new CsmFormatException($"node {index} is null"));
        }
        catch (JsonException ex)
        {
            throw new CsmFormatException($"node {index}, a {kind.GetString()}, does not match {CsmSchema.Version}: {ex.Message}");
        }
    }
}
