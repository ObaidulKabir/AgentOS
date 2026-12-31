using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Evaluation;

namespace AgentOS.Language.Results;

/// <summary>A type with its names resolved: aliases are followed, and their rules are collected in the <see cref="Slot"/> that uses them.</summary>
internal abstract class Shape;

internal sealed class ScalarShape(string name) : Shape
{
    public string Name { get; } = name;
}

internal sealed class EnumShape(IReadOnlyList<string> members) : Shape
{
    public IReadOnlyList<string> Members { get; } = members;
}

internal sealed class ListShape(Slot item, bool isSet) : Shape
{
    public Slot Item { get; } = item;
    public bool IsSet { get; } = isSet;
}

internal sealed class MapShape(Slot key, Slot value) : Shape
{
    public Slot Key { get; } = key;
    public Slot Value { get; } = value;
}

/// <summary>A record. Its fields are set after it is made, because a type can contain itself.</summary>
internal sealed class RecordShape(string name) : Shape
{
    public string Name { get; } = name;
    public IReadOnlyList<FieldShape> Fields { get; set; } = [];
}

/// <summary>A tagged union: an object whose field <see cref="CaseField"/> names the case, with the case's own fields beside it.</summary>
internal sealed class UnionShape(string name) : Shape
{
    public const string CaseField = "case";

    public string Name { get; } = name;
    public IReadOnlyList<CaseShape> Cases { get; set; } = [];
}

internal sealed class CaseShape(string name, IReadOnlyList<FieldShape> fields)
{
    public string Name { get; } = name;
    public IReadOnlyList<FieldShape> Fields { get; } = fields;
}

internal sealed class FieldShape(string name, CsmTypeRef type, Slot slot, string? defaultSource)
{
    private CheckedValue? _default;

    public string Name { get; } = name;

    /// <summary>The type as the author wrote it, with its aliases not followed.</summary>
    public CsmTypeRef Type { get; } = type;

    public Slot Slot { get; } = slot;
    public string? DefaultSource { get; } = defaultSource;

    /// <summary>Works the default out when it is first needed, because one default can need another. Null once that is done.</summary>
    public Action? ResolveDefault { get; set; }

    /// <summary>The checked default. Null when there is none, or when it is <c>null</c>.</summary>
    public CheckedValue? Default
    {
        get
        {
            ResolveDefault?.Invoke();
            return _default;
        }
        set => (_default, ResolveDefault) = (value, null);
    }
}

/// <summary>A place that holds a value: its shape, whether the value may be absent, and the rules it has to meet.</summary>
internal sealed class Slot(Shape shape, bool isOptional, IReadOnlyList<Rule> rules)
{
    public Shape Shape { get; } = shape;
    public bool IsOptional { get; } = isOptional;
    public IReadOnlyList<Rule> Rules { get; } = rules;
}

/// <summary>
/// One <c>where</c> rule. The value it is about is called <c>value</c>, and in a field's own rule also by the field's name. A rule sees no
/// other field: comparing fields is a contract's work. It can name the members of the module's enums.
/// </summary>
internal sealed class Rule(string source, Expr condition, string? fieldName, EvalContext names)
{
    public string Source { get; } = source;
    public Expr Condition { get; } = condition;
    public string? FieldName { get; } = fieldName;
    public EvalContext Names { get; } = names;
}

/// <summary>A value that fits: as it is published, and as an expression sees it.</summary>
/// <param name="Text">The published text without quotation marks, for a value that JSON writes as text.</param>
internal sealed record CheckedValue(string Json, object? Value, string? Text = null)
{
    public static CheckedValue OfText(string text, object value) => new(JsonText.String(text), value, text);
}
