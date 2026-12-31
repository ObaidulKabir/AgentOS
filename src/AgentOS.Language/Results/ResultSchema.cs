namespace AgentOS.Language.Results;

/// <summary>
/// Writes a type as a JSON schema: what a model is asked for (ADR-0065, point 4). The check is <see cref="ResultChecker"/>, never this
/// schema. Named records and unions are written once, under <c>$defs</c>, so that a type can contain itself.
/// </summary>
internal sealed class ResultSchema
{
    private readonly SortedDictionary<string, string> _definitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);

    public static string Of(Slot slot)
    {
        var schema = new ResultSchema();
        var members = schema.Members(slot, nullable: true);
        if (schema._definitions.Count > 0)
        {
            members.Add(("$defs", JsonText.Object(schema._definitions.Select(definition => (definition.Key, definition.Value)))));
        }

        return JsonText.Object(members);
    }

    /// <param name="slot">The place to describe.</param>
    /// <param name="nullable">Say that an optional value may be null. A field says it by not being required.</param>
    private List<(string, string)> Members(Slot slot, bool nullable)
    {
        var (members, note) = Members(slot.Shape);
        if (nullable && slot.IsOptional)
        {
            members = [("anyOf", JsonText.Array([JsonText.Object(members), JsonText.Object([Type("null")])]))];
        }

        var notes = new List<string>();
        if (note is not null)
        {
            notes.Add(note);
        }

        notes.AddRange(slot.Rules.Select(rule => $"Rule: {rule.Source}"));
        if (notes.Count > 0)
        {
            members.Add(("description", JsonText.String(string.Join(". ", notes))));
        }

        return members;
    }

    private static (string, string) Type(string name) => ("type", JsonText.String(name));

    private static List<(string, string)> Text(string format) => [Type("string"), ("format", JsonText.String(format))];

    private (List<(string, string)> Members, string? Note) Members(Shape shape) => shape switch
    {
        RecordShape record => (Reference(record.Name, () => JsonText.Object(Object(record.Fields, null))), null),
        UnionShape union => (Reference(union.Name, () =>
            JsonText.Object([("anyOf", JsonText.Array(union.Cases.Select(c => JsonText.Object(Object(c.Fields, c.Name)))))])), null),
        ListShape list => (
            [Type("array"), ("items", JsonText.Object(Members(list.Item, nullable: true))), .. list.IsSet ? [("uniqueItems", "true")] : Array.Empty<(string, string)>()], null),
        MapShape map => (
            [Type("object"), ("propertyNames", JsonText.Object(Members(map.Key, nullable: false))), ("additionalProperties", JsonText.Object(Members(map.Value, nullable: true)))], null),
        EnumShape named => ([Type("string"), ("enum", JsonText.Array(named.Members.Select(JsonText.String)))], null),
        ScalarShape { Name: var name } => name switch
        {
            "Text" => ([Type("string")], null),
            "Id" => ([Type("string"), ("minLength", "1")], null),
            "Bool" => ([Type("boolean")], null),
            "Int" => ([Type("integer")], null),
            "Decimal" => ([Type("number")], null),
            "Score" => ([Type("number"), ("minimum", "0"), ("maximum", "1")], null),
            "Percentage" => ([Type("number")], "80 means 80 %"),
            "Tokens" => ([Type("integer"), ("minimum", "0")], null),
            "Duration" => ([Type("string")], "A number and a unit (ms, sec, min, hour, day), such as 30 min"),
            "Bytes" => ([Type("string")], "A number and a unit (B, KB, MB, GB), such as 5 MB"),
            "Date" => (Text("date"), null),
            "Timestamp" => (Text("date-time"), null),
            "Url" => (Text("uri"), null),
            "Money" => (
                [
                    Type("object"),
                    ("properties", JsonText.Object(
                        [("amount", JsonText.Object([Type("number")])), ("currency", JsonText.Object([Type("string"), ("pattern", JsonText.String("^[A-Z]{3}$"))]))])),
                    ("required", "[\"amount\",\"currency\"]"),
                    ("additionalProperties", "false"),
                ], "currency is a code such as EUR"),
            _ => throw new InvalidOperationException($"No schema for the type '{name}'"),
        },
        _ => throw new InvalidOperationException($"No schema for {shape.GetType().Name}"),
    };

    private List<(string, string)> Reference(string name, Func<string> definition)
    {
        if (_started.Add(name))
        {
            _definitions[name] = definition();
        }

        return [("$ref", JsonText.String("#/$defs/" + name))];
    }

    private List<(string, string)> Object(IReadOnlyList<FieldShape> fields, string? caseName)
    {
        var properties = new List<(string, string)>();
        var required = new List<string>();
        if (caseName is not null)
        {
            properties.Add((UnionShape.CaseField, JsonText.Object([Type("string"), ("const", JsonText.String(caseName))])));
            required.Add(UnionShape.CaseField);
        }

        foreach (var field in fields)
        {
            var members = Members(field.Slot, nullable: false);
            if (field.Default is { } value)
            {
                members.Add(("default", value.Json));
            }
            else if (!field.Slot.IsOptional)
            {
                required.Add(field.Name);
            }

            properties.Add((field.Name, JsonText.Object(members)));
        }

        return
        [
            Type("object"),
            ("properties", JsonText.Object(properties)),
            ("required", JsonText.Array(required.Select(JsonText.String))),
            ("additionalProperties", "false"),
        ];
    }
}
