using AgentOS.Language.Ast;

namespace AgentOS.Language.Semantics;

/// <summary>
/// A resolved type (AOL §5). This is a small, concrete model for the MVP subset: scalars,
/// the three built-in generics (<c>List</c>, <c>Map</c>, <c>Ref</c>), and names resolved to a
/// local <c>type</c>/<c>artifact</c>/<c>enum</c> declaration. No units-of-measure dimension
/// checking and no cross-module resolution yet — see <see cref="Binder"/>.
/// </summary>
public abstract record TypeSymbol(string Name);

public sealed record BuiltInType(string Name) : TypeSymbol(Name);

public sealed record GenericType(string Name, IReadOnlyList<TypeSymbol> Arguments) : TypeSymbol(Name)
{
    public override string ToString() => $"{Name}<{string.Join(", ", Arguments)}>";
}

public sealed record DeclaredType(string Name, Declaration Declaration) : TypeSymbol(Name);

/// <summary>A type name that did not resolve. Carries a diagnostic was already reported for it, so later passes don't cascade.</summary>
public sealed record UnresolvedType(string Name) : TypeSymbol(Name);

public static class BuiltInTypes
{
    // AOL §5.2's scalar and quantity catalog, minus the ones not needed by this parser's subset yet.
    public static readonly HashSet<string> Scalars =
    [
        "Bool", "Int", "Decimal", "Text", "Id", "Url", "Timestamp", "Date",
        "Duration", "Money", "Tokens", "Percentage", "Score", "Bytes",
    ];

    public static readonly HashSet<string> Generics = ["List", "Set", "Map", "Ref"];
}
