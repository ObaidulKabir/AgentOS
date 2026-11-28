namespace AgentOS.Language.Syntax;

/// <param name="Value">
/// For <see cref="SyntaxKind.IntLiteral"/>: a boxed <see cref="long"/>.
/// For <see cref="SyntaxKind.DecimalLiteral"/>: a boxed <see cref="decimal"/>.
/// For <see cref="SyntaxKind.QuantityLiteral"/>: a <see cref="QuantityLiteralValue"/>.
/// For string/triple-quoted literals: the unescaped/dedented <see cref="string"/> content.
/// Otherwise null.
/// </param>
public sealed record Token(SyntaxKind Kind, string Text, TextSpan Span, object? Value = null)
{
    public override string ToString() => $"{Kind}:'{Text}'@{Span}";
}

/// <summary>A lexed quantity literal such as <c>2 USD</c>, <c>30 min</c>, <c>128k tokens</c>, <c>80%</c> (AOL §3.3).</summary>
public sealed record QuantityLiteralValue(decimal Number, string Unit);
