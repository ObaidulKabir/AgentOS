using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;

namespace AgentOS.Runtime.Services;

public sealed class AccessFileException(string message) : Exception(message);

/// <summary>
/// The bootstrap file a host applies to its access registry when it starts (ADR-0046): the first tenant, its administrator
/// and their grants. Applying it again changes nothing. Its grants may carry a grantor; those without one are installed by
/// the file itself.
/// </summary>
public static partial class AccessFile
{
    /// <summary>
    /// Reads <c>{ "tenants": [{ "id", "issuers": [alias] }], "principals": [{ "tenant", "id", "kind": "human" | "service" }],
    /// "grants": [{ "tenant", "principal", "action", "resource"?, "expires"?, "grantor"? }], "roles": [{ "tenant",
    /// "application", "role", "principals"?, "groups"? }] }</c>. Every section is optional; an unknown field is refused, and so
    /// is a grant with conditions, because conditions are not evaluated yet.
    /// </summary>
    public static AccessRecords Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new AccessFileException($"the access file is not valid JSON: {ex.Message}");
        }

        var top = Object(root, "the access file", "tenants", "principals", "grants", "roles");
        return new AccessRecords(
            Items(top, "tenants", (item, where) =>
            {
                var fields = Object(item, where, "id", "issuers");
                var issuers = Strings(fields, "issuers", where);
                return issuers.Count == 0
                    ? throw new AccessFileException($"{where} needs at least one issuer alias")
                    : new AccessTenant(new TenantId(Text(fields, "id", where)), issuers);
            }),
            Items(top, "principals", (item, where) =>
            {
                var fields = Object(item, where, "tenant", "id", "kind");
                var kind = Text(fields, "kind", where) switch
                {
                    "human" => PrincipalKind.Human,
                    "service" => PrincipalKind.Service,
                    var other => throw new AccessFileException($"{where} has the kind '{other}'; a principal is a human or a service"),
                };
                return new AccessPrincipal(new TenantId(Text(fields, "tenant", where)), new PrincipalId(Text(fields, "id", where)), kind);
            }),
            Items(top, "grants", (item, where) =>
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("conditions", out _))
                {
                    throw new AccessFileException($"{where} has conditions, which are not evaluated yet, so it is refused rather than read as unconditional");
                }

                var fields = Object(item, where, "tenant", "principal", "action", "resource", "expires", "grantor");
                return new Grant(
                    new TenantId(Text(fields, "tenant", where)),
                    new PrincipalId(Text(fields, "principal", where)),
                    Text(fields, "action", where),
                    fields.ContainsKey("resource") ? Text(fields, "resource", where) : ResourcePattern.Any,
                    fields.ContainsKey("expires") ? Time(fields, "expires", where) : null,
                    fields.ContainsKey("grantor") ? new PrincipalId(Text(fields, "grantor", where)) : null);
            }),
            Items(top, "roles", (item, where) =>
            {
                var fields = Object(item, where, "tenant", "application", "role", "principals", "groups");
                return new RoleBinding(
                    new TenantId(Text(fields, "tenant", where)),
                    Text(fields, "application", where),
                    Text(fields, "role", where),
                    fields.ContainsKey("principals") ? Strings(fields, "principals", where).Select(id => new PrincipalId(id)).ToList() : [],
                    fields.ContainsKey("groups") ? Strings(fields, "groups", where) : []);
            }));
    }

    private static List<T> Items<T>(Dictionary<string, JsonElement> top, string section, Func<JsonElement, string, T> read)
    {
        if (!top.TryGetValue(section, out var items))
        {
            return [];
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            throw new AccessFileException($"\"{section}\" must be a list");
        }

        return items.EnumerateArray().Select((item, index) => read(item, $"{section}[{index}]")).ToList();
    }

    private static Dictionary<string, JsonElement> Object(JsonElement element, string where, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new AccessFileException($"{where} must be an object");
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.TryAdd(field.Name, field.Value))
            {
                throw new AccessFileException($"{where} has the field '{field.Name}', which the access file does not define");
            }
        }

        return fields;
    }

    private static string Text(Dictionary<string, JsonElement> fields, string name, string where) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new AccessFileException($"{where} needs \"{name}\" as text");

    private static List<string> Strings(Dictionary<string, JsonElement> fields, string name, string where)
    {
        if (!fields.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Array
            || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
        {
            throw new AccessFileException($"{where} needs \"{name}\" as a list of text");
        }

        return value.EnumerateArray().Select(item => item.GetString()!.Trim()).ToList();
    }

    private static DateTimeOffset Time(Dictionary<string, JsonElement> fields, string name, string where)
    {
        // An expiry without an offset would mean a different instant on every host, so the offset is required.
        var text = Text(fields, name, where);
        return WithOffset().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : throw new AccessFileException($"{where} needs \"{name}\" as a time with its offset, such as 2027-01-01T00:00:00Z");
    }

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?(Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex WithOffset();
}
