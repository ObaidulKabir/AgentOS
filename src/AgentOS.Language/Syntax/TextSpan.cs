namespace AgentOS.Language.Syntax;

/// <summary>A half-open character range in source text, plus 1-based line/column for diagnostics (AOL §11.4).</summary>
public readonly record struct TextSpan(int Start, int Length, int Line, int Column)
{
    public int End => Start + Length;
    public override string ToString() => $"({Line},{Column})";
}
