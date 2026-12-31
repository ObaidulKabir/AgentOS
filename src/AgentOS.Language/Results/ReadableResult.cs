using System.Text.Json;

namespace AgentOS.Language.Results;

/// <summary>
/// Turns a published result into text that people, judges and built-in checks can read (ADR-0065, point 8). A record with one field is
/// that field's text; a record with more has each field under a heading line; a list has a blank line between its items; text is as the
/// model wrote it. The heading stands on its own line, because the citation check skips headings.
/// </summary>
internal static class ReadableResult
{
    private const string Between = "\n\n";

    public static string Of(Slot slot, string published)
    {
        try
        {
            using var document = JsonDocument.Parse(published, new JsonDocumentOptions { MaxDepth = int.MaxValue });
            return Read(document.RootElement, slot.Shape);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new ArgumentException("The text is not a published result of this type", nameof(published), ex);
        }
    }

    private static string Read(JsonElement element, Shape shape) => element.ValueKind == JsonValueKind.Null ? "null" : shape switch
    {
        RecordShape record => Fields(element, [.. record.Fields.Select(field => (field.Name, field.Slot.Shape))]),
        UnionShape union => Fields(element,
        [
            (UnionShape.CaseField, new ScalarShape("Text")),
            .. union.Cases.First(c => element.GetProperty(UnionShape.CaseField).ValueEquals(c.Name)).Fields.Select(field => (field.Name, field.Slot.Shape)),
        ]),
        ListShape list => string.Join(Between, element.EnumerateArray().Select(item => Read(item, list.Item.Shape))),
        MapShape map => string.Join(Between, element.EnumerateObject().Select(entry => Headed(entry.Name, Read(entry.Value, map.Value.Shape)))),
        ScalarShape { Name: "Money" } => $"{element.GetProperty("amount").GetRawText()} {element.GetProperty("currency").GetString()}",
        ScalarShape { Name: "Percentage" } => element.GetRawText() + "%",
        _ => element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText(),
    };

    private static string Fields(JsonElement element, IReadOnlyList<(string Name, Shape Shape)> fields)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("A record is written as an object");
        }

        return fields is [var only]
            ? element.TryGetProperty(only.Name, out var single) ? Read(single, only.Shape) : ""
            : string.Join(Between, fields
                .Where(field => element.TryGetProperty(field.Name, out _))
                .Select(field => Headed(field.Name, Read(element.GetProperty(field.Name), field.Shape))));
    }

    /// <summary>A map's key is the model's text, so its line breaks cannot be allowed to start a line of their own.</summary>
    private static string Headed(string name, string text) => $"# {name.ReplaceLineEndings(" ")}\n{text}";
}
