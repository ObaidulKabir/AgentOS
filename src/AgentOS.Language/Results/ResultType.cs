using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AgentOS.Language.Csm;

namespace AgentOS.Language.Results;

/// <summary>
/// A type that a capability returns, ready to be asked of a model and checked in its answer (ADR-0065). It is made from the compiled
/// module alone, has no state, and gives the same result for the same answer every time.
/// </summary>
/// <remarks>The check proves the shape of an answer, never that it is true.</remarks>
public sealed class ResultType
{
    /// <summary>The most problems, and the most undeclared fields, that one check names.</summary>
    public const int MaxProblems = 10;

    /// <summary>How deep an answer may be nested.</summary>
    public const int MaxDepth = 64;

    private readonly Slot _slot;

    private ResultType(string name, Slot slot)
    {
        Name = name;
        _slot = slot;
        IsPlainText = slot is { IsOptional: false, Rules.Count: 0, Shape: ScalarShape { Name: "Text" } };
        IsJson = slot.IsOptional || !ResultChecker.IsWrittenAsText(slot.Shape);
        Schema = ResultSchema.Of(slot);
    }

    /// <summary>The type as the capability names it, such as <c>Invoice</c> or <c>List&lt;Claim&gt;</c>.</summary>
    public string Name { get; }

    /// <summary>The type is <c>Text</c>, or another name for it without a rule: every answer fits and is published as it is.</summary>
    public bool IsPlainText { get; }

    /// <summary>
    /// What is published is JSON. False for a result that is one bare text, such as <c>-> Date</c>: that is written without quotation marks.
    /// </summary>
    public bool IsJson { get; }

    /// <summary>The type as a JSON schema, with each <c>where</c> rule in a description.</summary>
    public string Schema { get; }

    /// <summary>
    /// Makes the result type for <paramref name="type"/>. False when no answer can have the type, or when the module's own declaration is
    /// at fault, such as a field named twice or a default that does not fit; <paramref name="reason"/> then says why.
    /// </summary>
    public static bool TryCreate(
        CompiledModule module, CsmTypeRef type, [NotNullWhen(true)] out ResultType? result, [NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(type);
        try
        {
            result = new ResultType(NameOf(type), ResultTypeBuilder.Build(module, type));
            reason = null;
            return true;
        }
        catch (ResultTypeException ex)
        {
            result = null;
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>Checks a model's final answer. One pair of code-block marks around JSON is removed; JSON is not searched for inside prose.</summary>
    public ResultCheck Check(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return IsPlainText ? new ResultCheck(answer, [], []) : ResultChecker.Check(_slot, IsJson, answer);
    }

    /// <summary>A published result as text for a person, a judge or a built-in check.</summary>
    /// <exception cref="ArgumentException">The text was not published by <see cref="Check"/> for this type.</exception>
    public string ReadableText(string published)
    {
        ArgumentNullException.ThrowIfNull(published);
        return IsJson ? ReadableResult.Of(_slot, published) : published;
    }

    /// <summary>
    /// Finds the field that <paramref name="path"/> names, also through nested records: <c>supplier</c>, <c>name</c>. False when there is
    /// no such field; <paramref name="reason"/> then says why, for the author.
    /// </summary>
    public bool TryField(IReadOnlyList<string> path, [NotNullWhen(true)] out ResultField? field, [NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentOutOfRangeException.ThrowIfZero(path.Count, nameof(path));
        (field, reason) = (null, null);
        var slot = _slot;
        var optional = slot.IsOptional;
        var owner = Name;
        CsmTypeRef? type = null;
        for (var index = 0; index < path.Count; index++)
        {
            if (slot.Shape is not RecordShape record)
            {
                var what = index == 0 ? $"a result of type '{owner}'" : $"'{string.Join('.', path.Take(index))}' of type '{owner}'";
                reason = slot.Shape switch
                {
                    ListShape => $"{what} is a list, and an item of a list cannot be read by name",
                    MapShape => $"{what} is a map, and a value of a map cannot be read by name",
                    UnionShape => $"{what} is a union, and which fields it has depends on its case",
                    _ => $"{what} has no fields",
                };
                return false;
            }

            if (record.Fields.FirstOrDefault(candidate => candidate.Name == path[index]) is not { } found)
            {
                reason = $"'{record.Name}' has no field '{path[index]}'. Its fields are: {string.Join(", ", record.Fields.Select(candidate => candidate.Name))}";
                return false;
            }

            (slot, type) = (found.Slot, found.Type);
            owner = NameOf(found.Type);
            optional |= slot.IsOptional;
        }

        field = new ResultField([.. path], type!, optional, slot);
        return true;
    }

    /// <summary>
    /// The value of one field of a published result, as a later step is given it: a value that is written as text without its quotation
    /// marks, anything else as JSON. Null when the value is absent.
    /// </summary>
    /// <exception cref="ArgumentException">The text was not published by <see cref="Check"/> for this type.</exception>
    public string? FieldValue(string published, ResultField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return ReadField(published, field, value => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText());
    }

    /// <summary>One field of a published result as text for a judge or a built-in check. Null when the value is absent.</summary>
    /// <exception cref="ArgumentException">The text was not published by <see cref="Check"/> for this type.</exception>
    public string? ReadableField(string published, ResultField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return ReadField(published, field, value => ReadableResult.Read(value, field.Slot.Shape));
    }

    private static string? ReadField(string published, ResultField field, Func<JsonElement, string> write)
    {
        ArgumentNullException.ThrowIfNull(published);
        try
        {
            using var document = JsonDocument.Parse(published, new JsonDocumentOptions { MaxDepth = int.MaxValue });
            var value = document.RootElement;
            foreach (var name in field.Path)
            {
                if (value.ValueKind == JsonValueKind.Null || !value.TryGetProperty(name, out value))
                {
                    return Absent();
                }
            }

            return value.ValueKind == JsonValueKind.Null ? Absent() : write(value);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new ArgumentException("The text is not a published result of this type", nameof(published), ex);
        }

        // A result of this type always has the field, unless the type lets it be absent.
        string? Absent() => field.IsOptional ? null : throw new KeyNotFoundException($"The field '{string.Join('.', field.Path)}' is missing");
    }

    internal static string NameOf(CsmTypeRef type) =>
        type.Name + (type.TypeArguments.Count == 0 ? "" : $"<{string.Join(", ", type.TypeArguments.Select(NameOf))}>") + (type.IsOptional ? "?" : "");
}

/// <summary>One field of a result type, found by <see cref="ResultType.TryField"/>.</summary>
public sealed class ResultField
{
    internal ResultField(IReadOnlyList<string> path, CsmTypeRef type, bool isOptional, Slot slot)
    {
        Path = path;
        Type = type;
        IsOptional = isOptional;
        Slot = slot;
    }

    public IReadOnlyList<string> Path { get; }

    /// <summary>The type the author gave the field.</summary>
    public CsmTypeRef Type { get; }

    /// <summary>The value may be absent, because the field or a record around it may be.</summary>
    public bool IsOptional { get; }

    internal Slot Slot { get; }
}
