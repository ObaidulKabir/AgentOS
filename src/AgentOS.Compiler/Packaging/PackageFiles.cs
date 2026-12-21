using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOS.Compiler.Packaging;

/// <summary>A package's manifest, <c>package.json</c>: what the package is and which application it runs (ADR-0045).</summary>
/// <param name="Name">The module name.</param>
/// <param name="Version">A semantic version, from <c>aos build --version</c> until <c>package.aol</c> is parsed.</param>
/// <param name="Edition">The language edition the sources were written in.</param>
/// <param name="Entry">The application a host runs.</param>
public sealed record PackageManifest(string Name, string Version, string Edition, string Entry);

/// <summary>
/// A package's lock, <c>package.lock</c>: everything the package depends on, pinned (ADR-0045). Its SHA-256 is the package's
/// identity.
/// </summary>
/// <param name="Format">The package format, <see cref="PackageLayout.Format"/>.</param>
/// <param name="Compiler">The version of the compiler that built the CSM.</param>
/// <param name="CsmSchema">The schema version <c>csm.json</c> is written in.</param>
/// <param name="Entries">Every other entry of the package and its SHA-256, as <c>sha256:&lt;hex&gt;</c>.</param>
/// <param name="Dependencies">Package dependencies by name. Empty until a package registry exists.</param>
/// <param name="Imports">Each import the application names and how it resolves; today always <see cref="PackageLayout.EnvironmentBinding"/>.</param>
public sealed record PackageLock(
    string Format,
    string Compiler,
    string CsmSchema,
    IReadOnlyDictionary<string, string> Entries,
    IReadOnlyDictionary<string, string> Dependencies,
    IReadOnlyDictionary<string, string> Imports);

/// <summary>The fixed layout of an <c>.aopkg</c> (ADR-0045).</summary>
public static partial class PackageLayout
{
    public const string Format = "aopkg/1";

    /// <summary>The file extension of a package.</summary>
    public const string FileExtension = ".aopkg";
    public const string Manifest = "package.json";
    public const string Lock = "package.lock";
    public const string Csm = "csm.json";
    public const string ExtensionsFolder = "extensions/";
    public const string DefaultVersion = "0.0.0-dev";

    /// <summary>An import supplied when the application is deployed, by the tools file, rather than by a package.</summary>
    public const string EnvironmentBinding = "environment";

    public static string SourceEntry(string moduleName) => "sources/" + moduleName + ".aol";

    public static bool IsVersion(string version) => SemanticVersion().IsMatch(version);

    [GeneratedRegex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)(\.(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*))*)?(\+[0-9a-zA-Z-]+(\.[0-9a-zA-Z-]+)*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SemanticVersion();
}

/// <summary>Writes the manifest and the lock in canonical form, and reads them back strictly.</summary>
internal static class PackageFiles
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Write(PackageManifest manifest) => Bytes(new JsonObject
    {
        ["edition"] = manifest.Edition,
        ["entry"] = manifest.Entry,
        ["name"] = manifest.Name,
        ["version"] = manifest.Version,
    });

    public static byte[] Write(PackageLock lockFile) => Bytes(new JsonObject
    {
        ["compiler"] = lockFile.Compiler,
        ["csmSchema"] = lockFile.CsmSchema,
        ["dependencies"] = Map(lockFile.Dependencies),
        ["entries"] = Map(lockFile.Entries),
        ["format"] = lockFile.Format,
        ["imports"] = Map(lockFile.Imports),
    });

    public static string Text(byte[] bytes, string entry)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new PackageRefusedException($"entry '{entry}' is not UTF-8 text");
        }
    }

    public static PackageManifest ReadManifest(byte[] bytes)
    {
        var root = Object(bytes, PackageLayout.Manifest, "edition", "entry", "name", "version");
        var manifest = new PackageManifest(
            String(root, PackageLayout.Manifest, "name"),
            String(root, PackageLayout.Manifest, "version"),
            String(root, PackageLayout.Manifest, "edition"),
            String(root, PackageLayout.Manifest, "entry"));
        return PackageLayout.IsVersion(manifest.Version)
            ? manifest
            : throw new PackageRefusedException($"entry '{PackageLayout.Manifest}' has the version '{manifest.Version}', which is not a semantic version");
    }

    public static PackageLock ReadLock(byte[] bytes)
    {
        var root = Object(bytes, PackageLayout.Lock, "compiler", "csmSchema", "dependencies", "entries", "format", "imports");
        return new PackageLock(
            String(root, PackageLayout.Lock, "format"),
            String(root, PackageLayout.Lock, "compiler"),
            String(root, PackageLayout.Lock, "csmSchema"),
            StringMap(root, "entries"),
            StringMap(root, "dependencies"),
            StringMap(root, "imports"));
    }

    private static byte[] Bytes(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());

    private static JsonObject Map(IReadOnlyDictionary<string, string> values)
    {
        var map = new JsonObject();
        foreach (var (key, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            map[key] = value;
        }

        return map;
    }

    private static JsonElement Object(byte[] bytes, string entry, params string[] fields)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(Text(bytes, entry));
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new PackageRefusedException($"entry '{entry}' is not JSON: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new PackageRefusedException($"entry '{entry}' is not a JSON object");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in root.EnumerateObject())
        {
            if (!fields.Contains(field.Name, StringComparer.Ordinal) || !seen.Add(field.Name))
            {
                throw new PackageRefusedException($"entry '{entry}' has the field '{field.Name}', which {PackageLayout.Format} does not define");
            }
        }

        var missing = fields.FirstOrDefault(field => !seen.Contains(field));
        return missing is null ? root : throw new PackageRefusedException($"entry '{entry}' has no '{missing}'");
    }

    private static string String(JsonElement root, string entry, string field) =>
        root.GetProperty(field) is { ValueKind: JsonValueKind.String } value && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new PackageRefusedException($"entry '{entry}' needs '{field}' as text");

    private static Dictionary<string, string> StringMap(JsonElement root, string field)
    {
        var value = root.GetProperty(field);
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Lock}' needs '{field}' as an object");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in value.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String || !map.TryAdd(pair.Name, pair.Value.GetString()!))
            {
                throw new PackageRefusedException($"entry '{PackageLayout.Lock}' has '{field}.{pair.Name}', which is not text or appears twice");
            }
        }

        return map;
    }
}
