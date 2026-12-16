using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Resources;

/// <summary>
/// Where model offerings come from (ADR-0038). Every source turns its input into the same local offerings file that
/// <see cref="OfferingCatalog.Parse"/> reads, and records its name before the version, for example
/// <c>modellattice@2026-12-17T00:00:00Z</c>. Selection, allocation and the gateway never see the source.
/// </summary>
public interface IOfferingSource
{
    /// <summary>The name recorded before the version.</summary>
    string Name { get; }

    /// <summary>Builds the snapshot from the source's input: a selection file, or the offerings file itself.</summary>
    Task<OfferingSnapshot> SnapshotAsync(string input, CancellationToken cancellationToken = default);
}

/// <summary>
/// ModelLattice (ADR-0008). The input is the selection file: the offerings to take, their tiers and the key variable
/// for each provider.
/// </summary>
public sealed class ModelLatticeSource(HttpClient http, Uri baseUrl, TimeProvider? clock = null) : IOfferingSource
{
    public string Name => "modellattice";

    public Task<OfferingSnapshot> SnapshotAsync(string input, CancellationToken cancellationToken = default) =>
        ModelLatticeAdapter.SnapshotAsync(http, baseUrl, input, clock, cancellationToken);
}

/// <summary>
/// A hand-written offerings file (ADR-0038), for models no remote catalogue lists or for a list the user keeps. Each
/// offering's family, tier and context window are the user's own. The file is checked and written out with its
/// version prefixed by the source name, and its other fields (such as provider connections) are kept as they are.
/// </summary>
public sealed class FileOfferingSource(TimeProvider? clock = null) : IOfferingSource
{
    public string Name => "file";

    public Task<OfferingSnapshot> SnapshotAsync(string input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var catalog = OfferingCatalog.Parse(input);
        var given = catalog.Version == "unversioned"
            ? (clock ?? TimeProvider.System).GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : catalog.Version;
        var version = given.StartsWith(Name + "@", StringComparison.Ordinal) ? given : Name + "@" + given;

        var document = JsonNode.Parse(input)!.AsObject();
        document["version"] = version;
        var json = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        return Task.FromResult(new OfferingSnapshot(json, catalog.Offerings.Count, []));
    }
}
