using System.Globalization;
using System.Text;
using AgentOS.Language.Ast;

namespace AgentOS.Language.Formatting;

/// <summary>
/// Prints an expression AST back to AOL source. Deliberately conservative: every compound
/// sub-expression (binary, unary, ternary, coalesce, range) nested inside another gets explicit
/// parentheses, so the printed text re-parses to the same tree regardless of precedence. That
/// makes the output sometimes more parenthesized than a hand-written form — a known, intentional
/// simplification; a formatter that elides provably redundant parentheses is future work.
/// </summary>
public static class ExprPrinter
{
    public static string Print(Expr expr) => expr switch
    {
        IntLiteralExpr e => e.Value.ToString(CultureInfo.InvariantCulture),
        DecimalLiteralExpr e => e.Value.ToString(CultureInfo.InvariantCulture),
        StringLiteralExpr e => Quote(e.Value),
        BoolLiteralExpr e => e.Value ? "true" : "false",
        NullLiteralExpr => "null",
        QuantityLiteralExpr e => e.Unit == "%"
            ? e.Number.ToString(CultureInfo.InvariantCulture) + "%"
            : e.Number.ToString(CultureInfo.InvariantCulture) + " " + e.Unit,
        IdentifierExpr e => e.Name,
        ListExpr e => "[" + string.Join(", ", e.Elements.Select(Print)) + "]",
        MapExpr e => "{" + string.Join(", ", e.Entries.Select(kv => $"{Print(kv.Key)}: {Print(kv.Value)}")) + "}",
        MemberAccessExpr e => $"{Atom(e.Target)}{(e.Optional ? "?." : ".")}{e.Member}",
        IndexExpr e => $"{Atom(e.Target)}[{Print(e.Index)}]",
        CallExpr e => $"{Atom(e.Callee)}({string.Join(", ", e.Arguments.Select(Print))})",
        UnaryExpr e => (e.Operator == UnaryOperator.Not ? "!" : "-") + Atom(e.Operand),
        // A range is only legal directly after 'in' (it is not a general expression), so it must not be parenthesized there.
        BinaryExpr { Operator: BinaryOperator.In, Right: RangeExpr range } e => $"{Atom(e.Left)} in {Print(range)}",
        BinaryExpr e => $"{Atom(e.Left)} {OperatorText(e.Operator)} {Atom(e.Right)}",
        RangeExpr e => $"{Atom(e.Low)}..{Atom(e.High)}",
        TernaryExpr e => $"{Atom(e.Condition)} ? {Atom(e.WhenTrue)} : {Atom(e.WhenFalse)}",
        CoalesceExpr e => $"{Atom(e.Left)} ?? {Atom(e.Right)}",
        MatchExpr e => $"match {Atom(e.Subject)} {{ {string.Join(", ", e.Arms.Select(PrintArm))} }}",
        _ => throw new NotSupportedException($"Cannot print {expr.GetType().Name}"),
    };

    /// <summary>Prints a child expression, parenthesized if it is compound.</summary>
    private static string Atom(Expr e) =>
        e is BinaryExpr or UnaryExpr or TernaryExpr or CoalesceExpr or RangeExpr or MatchExpr
            ? "(" + Print(e) + ")"
            : Print(e);

    private static string PrintArm(MatchArm arm) =>
        $"{arm.CaseName}" + (arm.Bindings.Count == 0 ? "" : $"({string.Join(", ", arm.Bindings)})") + $" -> {Print(arm.Body)}";

    internal static string OperatorText(BinaryOperator op) => op switch
    {
        BinaryOperator.Add => "+",
        BinaryOperator.Subtract => "-",
        BinaryOperator.Multiply => "*",
        BinaryOperator.Divide => "/",
        BinaryOperator.Modulo => "%",
        BinaryOperator.Equal => "==",
        BinaryOperator.NotEqual => "!=",
        BinaryOperator.Less => "<",
        BinaryOperator.LessOrEqual => "<=",
        BinaryOperator.Greater => ">",
        BinaryOperator.GreaterOrEqual => ">=",
        BinaryOperator.And => "&&",
        BinaryOperator.Or => "||",
        BinaryOperator.In => "in",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    internal static string Quote(string value)
    {
        var sb = new StringBuilder("'");
        foreach (char c in value)
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '\'' => "\\'",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c.ToString(),
            });
        }
        return sb.Append('\'').ToString();
    }
}
