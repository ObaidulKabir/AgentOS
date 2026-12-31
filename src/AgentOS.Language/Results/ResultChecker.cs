using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentOS.Language.Evaluation;

namespace AgentOS.Language.Results;

/// <summary>One check of one answer. It collects what is wrong and builds the published text as it goes.</summary>
internal sealed partial class ResultChecker
{
    /// <summary>
    /// How many steps one rule may take. An answer is the model's text, and a rule that walks a list inside a walk of the same list
    /// takes time that grows with its square.
    /// </summary>
    private const int MaxRuleSteps = 2_000_000;

    /// <summary>How many names a message lists before it stops.</summary>
    private const int MaxNames = 20;

    private readonly List<ResultProblem> _problems = [];
    private readonly List<string> _undeclared = [];

    private bool IsFull => _problems.Count >= ResultType.MaxProblems;

    /// <summary>A value that JSON writes as text, so that it can be a map's key, or an answer without quotation marks.</summary>
    public static bool IsWrittenAsText(Shape shape) => shape is EnumShape
        or ScalarShape { Name: "Text" or "Id" or "Url" or "Date" or "Timestamp" or "Duration" or "Bytes" };

    /// <summary>What an expression throws when it cannot be worked out for a value.</summary>
    public static bool IsRuleFailure(Exception ex) => ex is EvaluationException or ArithmeticException or ArgumentException;

    public static ResultCheck Check(Slot slot, bool isJson, string answer)
    {
        var checker = new ResultChecker();
        if (!isJson)
        {
            // Text with a rule stays exactly as it was written. Anything else that is one bare text may come with marks around it.
            var text = slot.Shape is ScalarShape { Name: "Text" } ? answer : Unquoted(WithoutCodeBlock(answer));
            return checker.Text(text, slot, "") is { } bare ? new ResultCheck(bare.Text, [], []) : checker.Failed();
        }

        var json = WithoutCodeBlock(answer);
        if (!TryParse(json, out var document))
        {
            // Told apart, because the two need different corrections.
            if (IsJsonOfAnyDepth(json))
            {
                checker.Problem("", $"at most {ResultType.MaxDepth} levels of nesting", "more");
            }
            else
            {
                checker.Problem("", "JSON and nothing else", json.Length == 0 ? "no text" : $"text that is not JSON: {JsonText.Quoted(json)}");
            }

            return checker.Failed();
        }

        using (document)
        {
            var value = checker.Value(document.RootElement, slot, "");
            return checker._problems.Count > 0 ? checker.Failed() : new ResultCheck(value?.Json ?? "null", [], checker._undeclared);
        }
    }

    /// <summary>Checks a default, which the builder has written as JSON. The value is null when the default is <c>null</c>.</summary>
    public static (CheckedValue? Value, ResultCheck Check) CheckDefault(Slot slot, string json)
    {
        var checker = new ResultChecker();
        using var document = JsonDocument.Parse(json);
        var value = checker.Value(document.RootElement, slot, "");
        return (value, new ResultCheck(value?.Json, checker._problems, checker._undeclared));
    }

    private ResultCheck Failed() => new(null, _problems, _undeclared);

    // ----- the answer's text -----

    private static bool TryParse(string json, out JsonDocument document)
    {
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = ResultType.MaxDepth });
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            document = null!;
            return false;
        }
    }

    /// <summary>Reads tokens only: a <see cref="JsonDocument"/> takes time that grows with the square of the depth.</summary>
    private static bool IsJsonOfAnyDepth(string json)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { MaxDepth = int.MaxValue });
            while (reader.Read())
            {
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Removes one pair of code-block marks, which many models put around JSON.</summary>
    private static string WithoutCodeBlock(string answer)
    {
        var text = answer.Trim();
        var match = CodeBlock().Match(text);
        return match.Success ? match.Groups[1].Value.Trim() : text;
    }

    [GeneratedRegex(@"\A```[A-Za-z0-9_+-]*[ \t]*\r?\n(.*)\n[ \t]*```\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CodeBlock();

    [GeneratedRegex(@"\[\d+\]", RegexOptions.CultureInvariant)]
    private static partial Regex Position();

    /// <summary>A bare text without the quotation marks it may have come in.</summary>
    private static string Unquoted(string text)
    {
        if (!text.StartsWith('"') || !TryParse(text, out var document))
        {
            return text;
        }

        using (document)
        {
            return TextOf(document.RootElement) ?? text;
        }
    }

    /// <summary>The text of a JSON string, or null when it holds half of a character pair, which is not text.</summary>
    private static string? TextOf(JsonElement element)
    {
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string? NameOf(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // ----- values -----

    /// <summary>Null when the value is absent, or when it does not fit and a problem says so.</summary>
    private CheckedValue? Value(JsonElement element, Slot slot, string path)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            if (!slot.IsOptional)
            {
                Problem(path, Expected(slot.Shape), "null");
            }

            return null;
        }

        var value = slot.Shape switch
        {
            RecordShape record => Record(element, record, path),
            UnionShape union => Union(element, union, path),
            ListShape list => List(element, list, path),
            MapShape map => Map(element, map, path),
            ScalarShape { Name: "Money" } => Money(element, path),
            ScalarShape { Name: "Bool" } => element.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? new CheckedValue(element.GetBoolean() ? "true" : "false", element.GetBoolean())
                : Problem(path, Expected(slot.Shape), Found(element)),
            ScalarShape { Name: "Int" or "Decimal" or "Score" or "Percentage" or "Tokens" } number => Number(element, number, path),
            _ when element.ValueKind != JsonValueKind.String => Problem(path, Expected(slot.Shape), Found(element)),
            _ => TextOf(element) is { } text ? Written(text, slot.Shape, path) : Problem(path, Expected(slot.Shape), "text with half of a character pair"),
        };
        return value is not null && MeetsRules(value, slot, path) ? value : null;
    }

    /// <summary>A value that is written as text and came without JSON around it: a map's key, or a bare answer.</summary>
    private CheckedValue? Text(string text, Slot slot, string path) =>
        Written(text, slot.Shape, path) is { } value && MeetsRules(value, slot, path) ? value : null;

    private CheckedValue? Written(string text, Shape shape, string path)
    {
        if (shape is EnumShape named)
        {
            return Member(text, named) is { } member
                ? CheckedValue.OfText(member, member)
                : Problem(path, Expected(shape), Found(text));
        }

        var name = ((ScalarShape)shape).Name;
        if (name is "Duration" or "Bytes")
        {
            return Quantity(text, name) ?? Problem(path, Expected(shape), Found(text));
        }

        // PostgreSQL cannot store a zero character in text, so it is refused here, where the model can still correct it.
        object? value = text.Contains('\0', StringComparison.Ordinal) ? null : name switch
        {
            "Text" => text,
            "Id" => string.IsNullOrWhiteSpace(text) ? null : text,
            "Url" => IsWebAddress(text) ? text : null,
            "Date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null,
            "Timestamp" => InUtc(text),
            _ => null,
        };
        return value is null ? Problem(path, Expected(shape), Found(text)) : CheckedValue.OfText(text, value);
    }

    private static string? Member(string text, EnumShape shape)
    {
        if (shape.Members.Contains(text, StringComparer.Ordinal))
        {
            return text;
        }

        var near = shape.Members.Where(member => string.Equals(member, text, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).ToList();
        return near.Count == 1 ? near[0] : null;
    }

    private static bool IsWebAddress(string text) =>
        !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && text.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
        && uri.Host.Length > 0;

    [GeneratedRegex(@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\z", RegexOptions.ECMAScript | RegexOptions.CultureInvariant)]
    private static partial Regex TimestampForm();

    /// <summary>The moment in UTC, so that two moments with different offsets compare in the right order. Null when it is not a timestamp.</summary>
    private static string? InUtc(string text) =>
        TimestampForm().IsMatch(text)
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment)
            ? moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)
            : null;

    [GeneratedRegex(@"\A(\d{1,20}(?:\.\d{1,20})?) ?([A-Za-z]+)\z", RegexOptions.ECMAScript | RegexOptions.CultureInvariant)]
    private static partial Regex QuantityForm();

    private static CheckedValue? Quantity(string text, string name)
    {
        var match = QuantityForm().Match(text);
        if (!match.Success || !JsonText.TryNumber(match.Groups[1].Value, out var number))
        {
            return null;
        }

        var unit = match.Groups[2].Value;
        if (name == "Duration" ? !Units.IsTime(unit) : !Units.IsSize(unit))
        {
            return null;
        }

        try
        {
            return CheckedValue.OfText($"{JsonText.Number(number)} {unit}", Units.Common(new Quantity(number, unit)));
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private CheckedValue? Number(JsonElement element, ScalarShape shape, string path)
    {
        if (element.ValueKind != JsonValueKind.Number)
        {
            return Problem(path, Expected(shape), Found(element));
        }

        if (!JsonText.TryNumber(element.GetRawText(), out var number))
        {
            return Problem(path, "a number with at most 28 digits", Found(element));
        }

        var whole = number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue;
        object? value = shape.Name switch
        {
            "Decimal" => number,
            "Score" => number is >= 0 and <= 1 ? number : null,
            "Percentage" => new Quantity(number, "%"),
            "Int" => whole ? (long)number : null,
            _ => whole && number >= 0 ? new Quantity(decimal.Truncate(number), "tokens") : null,
        };
        return value is null
            ? Problem(path, Expected(shape), Found(element))
            : new CheckedValue(JsonText.Number(shape.Name is "Int" or "Tokens" ? decimal.Truncate(number) : number), value);
    }

    private CheckedValue? Money(JsonElement element, string path)
    {
        if (Properties(element, "an object with an amount and a currency", path) is not { } properties)
        {
            return null;
        }

        CheckedValue? amount = null;
        string? currency = null;
        var amountPath = Under(path, "amount");
        var currencyPath = Under(path, "currency");
        if (properties.TryGetValue("amount", out var amountElement))
        {
            amount = Number(amountElement, new ScalarShape("Decimal"), amountPath);
        }
        else
        {
            Problem(amountPath, "a number", "nothing");
        }

        if (!properties.TryGetValue("currency", out var currencyElement))
        {
            Problem(currencyPath, "a currency code such as EUR", "nothing");
        }
        else if (currencyElement.ValueKind == JsonValueKind.String && TextOf(currencyElement) is { Length: 3 } code && code.All(char.IsAsciiLetterUpper))
        {
            currency = code;
        }
        else
        {
            Problem(currencyPath, "a currency code such as EUR", Found(currencyElement));
        }

        NoteUndeclared(properties.Keys, ["amount", "currency"], path);
        return amount is null || currency is null
            ? null
            : new CheckedValue(JsonText.Object([("amount", amount.Json), ("currency", JsonText.String(currency))]), new Quantity((decimal)amount.Value!, currency));
    }

    private CheckedValue? Record(JsonElement element, RecordShape shape, string path) =>
        Properties(element, Expected(shape), path) is { } properties ? Fields(properties, shape.Fields, null, path) : null;

    private CheckedValue? Union(JsonElement element, UnionShape shape, string path)
    {
        if (Properties(element, Expected(shape), path) is not { } properties)
        {
            return null;
        }

        var casePath = Under(path, UnionShape.CaseField);
        var expected = OneOf(shape.Cases.Select(c => c.Name));
        if (!properties.TryGetValue(UnionShape.CaseField, out var tag))
        {
            return Problem(casePath, expected, "nothing");
        }

        var name = tag.ValueKind == JsonValueKind.String ? TextOf(tag) : null;
        return shape.Cases.FirstOrDefault(c => c.Name == name) is { } found
            ? Fields(properties, found.Fields, found.Name, path)
            : Problem(casePath, expected, Found(tag));
    }

    private CheckedValue? Fields(Dictionary<string, JsonElement> properties, IReadOnlyList<FieldShape> fields, string? caseName, string path)
    {
        var before = _problems.Count;
        var written = new List<(string, string)>();
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (caseName is not null)
        {
            written.Add((UnionShape.CaseField, JsonText.String(caseName)));
            values[UnionShape.CaseField] = caseName;
        }

        foreach (var field in fields)
        {
            // Left out, or null in a field that may be absent: both mean absent.
            var isAbsent = !properties.TryGetValue(field.Name, out var element) || (element.ValueKind == JsonValueKind.Null && field.Slot.IsOptional);
            var value = isAbsent ? field.Default : Value(element, field.Slot, Under(path, field.Name));
            if (isAbsent && value is null && !field.Slot.IsOptional)
            {
                Problem(Under(path, field.Name), Expected(field.Slot.Shape), "nothing");
            }

            if (value is not null)
            {
                written.Add((field.Name, value.Json));
            }

            values[field.Name] = value?.Value;
        }

        NoteUndeclared(properties.Keys, caseName is null ? fields.Select(f => f.Name) : fields.Select(f => f.Name).Append(UnionShape.CaseField), path);
        return _problems.Count > before || IsFull ? null : new CheckedValue(JsonText.Object(written), values);
    }

    private CheckedValue? List(JsonElement element, ListShape shape, string path)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return Problem(path, Expected(shape), Found(element));
        }

        var before = _problems.Count;
        var written = new List<string>();
        var values = new List<object?>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (IsFull)
            {
                return null;
            }

            var itemPath = $"{path}[{index++}]";
            var itemProblems = _problems.Count;
            var value = Value(item, shape.Item, itemPath);
            if (_problems.Count > itemProblems)
            {
                continue;
            }

            if (shape.IsSet && !known.Add(Identity(value?.Value)))
            {
                Problem(itemPath, "a value that the set does not have yet", "one that it has");
                continue;
            }

            written.Add(value?.Json ?? "null");
            values.Add(value?.Value);
        }

        return _problems.Count > before ? null : new CheckedValue(JsonText.Array(written), values);
    }

    private CheckedValue? Map(JsonElement element, MapShape shape, string path)
    {
        if (Properties(element, Expected(shape), path) is not { } properties)
        {
            return null;
        }

        var before = _problems.Count;
        var written = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, item) in properties)
        {
            if (IsFull)
            {
                return null;
            }

            var entryPath = $"{path}[{JsonText.Quoted(name)}]";
            var entryProblems = _problems.Count;
            var key = Text(name, shape.Key, entryPath);
            var value = Value(item, shape.Value, entryPath);
            if (_problems.Count > entryProblems)
            {
                continue;
            }

            // Two names can be one key once they are written as declared, such as "eu" and "EU".
            var keyText = key!.Text!;
            if (!written.TryAdd(keyText, value?.Json ?? "null"))
            {
                Problem(entryPath, "each key once", "a key that the map has already");
                continue;
            }

            values[keyText] = value?.Value;
        }

        // Sorted, because the order of an object's names carries no meaning and must not change the hash.
        return _problems.Count > before ? null : new CheckedValue(JsonText.Object(written.Select(entry => (entry.Key, entry.Value))), values);
    }

    /// <summary>The object's members by name, or null when it is not an object or names one twice: two readers could then see different values.</summary>
    private Dictionary<string, JsonElement>? Properties(JsonElement element, string expected, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            Problem(path, expected, Found(element));
            return null;
        }

        var before = _problems.Count;
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (IsFull)
            {
                return null;
            }

            if (NameOf(property) is not { } name || name.Contains('\0', StringComparison.Ordinal))
            {
                Problem(path, "names that are text", "a name that is not");
            }
            else if (!properties.TryAdd(name, property.Value))
            {
                Problem(Under(path, name), "the name once", "it more than once");
            }
        }

        return _problems.Count > before ? null : properties;
    }

    // ----- rules -----

    private bool MeetsRules(CheckedValue value, Slot slot, string path)
    {
        foreach (var rule in slot.Rules)
        {
            var variables = new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = value.Value };
            if (rule.FieldName is { } name)
            {
                variables[name] = value.Value;
            }

            if (!IsMet(rule, new EvalContext(variables, rule.Names, new EvalSteps(MaxRuleSteps))))
            {
                Problem(path, $"a value that meets the rule {rule.Source}", Counted(value));
                return false;
            }
        }

        return true;
    }

    /// <summary>A rule that cannot be worked out for a value counts as not met.</summary>
    private static bool IsMet(Rule rule, EvalContext context)
    {
        try
        {
            return Evaluator.Evaluate(rule.Condition, context) is true;
        }
        catch (Exception ex) when (IsRuleFailure(ex))
        {
            return false;
        }
    }

    /// <summary>One text for equal values, whatever way they were written: 1 and 1.0, or 60 min and 1 hour.</summary>
    private static string Identity(object? value) => value switch
    {
        null => "null",
        string s => JsonText.String(s),
        bool b => b ? "true" : "false",
        long l => Plain(l),
        decimal d => Plain(d),
        Quantity q => $"({Plain(q.Number)} {q.Unit})",
        List<object?> list => JsonText.Array(list.Select(Identity)),
        Dictionary<string, object?> map => JsonText.Object(map.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => (entry.Key, Identity(entry.Value)))),
        _ => throw new InvalidOperationException($"A checked value cannot be a {value.GetType().Name}"),
    };

    private static string Plain(decimal number)
    {
        var text = JsonText.Number(number);
        return text.Contains('.', StringComparison.Ordinal) ? text.TrimEnd('0').TrimEnd('.') : text;
    }

    // ----- messages -----

    private CheckedValue? Problem(string path, string expected, string found)
    {
        if (!IsFull)
        {
            _problems.Add(new ResultProblem(path, expected, found));
        }

        return null;
    }

    private void NoteUndeclared(IEnumerable<string> names, IEnumerable<string> declared, string path)
    {
        foreach (var name in names.Except(declared, StringComparer.Ordinal))
        {
            if (_undeclared.Count >= ResultType.MaxProblems)
            {
                return;
            }

            var noted = Position().Replace(Under(path, name), "[]");
            if (!_undeclared.Contains(noted))
            {
                _undeclared.Add(noted);
            }
        }
    }

    /// <summary>A name the model chose is quoted and cut, unless it looks like a field's name.</summary>
    private static string Under(string path, string name)
    {
        var isPlain = name.Length is > 0 and <= JsonText.QuotedLength && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        var shown = isPlain ? name : JsonText.Quoted(name);
        return path.Length == 0 ? shown : $"{path}.{shown}";
    }

    private static string OneOf(IEnumerable<string> names)
    {
        var all = names.ToList();
        return $"one of {string.Join(", ", all.Take(MaxNames))}{(all.Count > MaxNames ? $" and {all.Count - MaxNames} more" : "")}";
    }

    internal static string Expected(Shape shape) => shape switch
    {
        RecordShape record => $"an object for {record.Name}",
        UnionShape union => $"an object for {union.Name} with the field '{UnionShape.CaseField}'",
        ListShape { IsSet: true } => "a list without repeated values",
        ListShape => "a list",
        MapShape => "an object with one name for each key",
        EnumShape named => OneOf(named.Members),
        ScalarShape { Name: var name } => name switch
        {
            "Text" => "text",
            "Id" => "text that is not empty",
            "Bool" => "true or false",
            "Int" => "a whole number",
            "Decimal" => "a number",
            "Money" => "an object with an amount and a currency",
            "Score" => "a number from 0 to 1",
            "Percentage" => "a number, where 80 means 80 %",
            "Tokens" => "a whole number from 0",
            "Duration" => "text with a number and a unit of time, such as \"30 min\"",
            "Bytes" => "text with a number and a unit of size, such as \"5 MB\"",
            "Date" => "a date such as \"2026-12-31\"",
            "Timestamp" => "a date and time with its offset from UTC, such as \"2026-12-31T14:30:00Z\"",
            "Url" => "a full web address, such as \"https://example.com/page\"",
            _ => name,
        },
        _ => throw new InvalidOperationException($"Unknown shape {shape.GetType().Name}"),
    };

    private static string Found(string text) => text.Length == 0 ? "empty text" : $"the text {JsonText.Quoted(text)}";

    private static string Found(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "a list",
        JsonValueKind.String => TextOf(element) is { } text ? Found(text) : "text with half of a character pair",
        JsonValueKind.Number => element.GetRawText() is { Length: <= JsonText.QuotedLength } raw ? $"the number {raw}" : "a longer number",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => "null",
    };

    /// <summary>What a rule was asked about, with its length, because many rules are about that.</summary>
    private static string Counted(CheckedValue value) => value.Value switch
    {
        string when value.Text is { Length: > 0 } text => $"{Found(text)} of {text.Length} characters",
        _ when value.Text is { } text => Found(text),
        List<object?> list => $"a list of {list.Count}",
        Dictionary<string, object?> => "an object",
        Quantity q => JsonText.Number(q.Number) + (q.Unit == "%" ? "%" : " " + q.Unit),
        bool b => b ? "true" : "false",
        long l => $"the number {JsonText.Number(l)}",
        decimal d => $"the number {JsonText.Number(d)}",
        _ => "null",
    };
}
