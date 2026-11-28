using AgentOS.Language.Syntax;

namespace AgentOS.Language.Ast;

/// <summary>
/// CEL-shaped expression AST (AOL §6, ADR-0035). This is Agent OS's own parse tree for the
/// subset of CEL syntax AOL embeds directly (no delegation to a third-party CEL parser —
/// ADR-0035 Option B). Later passes (AOL §11, "Compilation") lower this into the CSM's
/// canonical CEL checked-expression form; that lowering is not implemented yet.
/// </summary>
public abstract record Expr(TextSpan Span);

public sealed record IntLiteralExpr(long Value, TextSpan Span) : Expr(Span);
public sealed record DecimalLiteralExpr(decimal Value, TextSpan Span) : Expr(Span);
public sealed record StringLiteralExpr(string Value, TextSpan Span) : Expr(Span);
public sealed record BoolLiteralExpr(bool Value, TextSpan Span) : Expr(Span);
public sealed record NullLiteralExpr(TextSpan Span) : Expr(Span);

/// <summary>A number immediately followed (same line) by a unit word or a directly-adjacent '%' — AOL §3.3.</summary>
public sealed record QuantityLiteralExpr(decimal Number, string Unit, TextSpan Span) : Expr(Span);

public sealed record IdentifierExpr(string Name, TextSpan Span) : Expr(Span);

public sealed record ListExpr(IReadOnlyList<Expr> Elements, TextSpan Span) : Expr(Span);

/// <summary>A map entry's key is a full expression, evaluated at runtime like any other (real
/// CEL semantics) — it is NOT implicitly a string literal the way a bare key is in JS/Python
/// object literals. <c>{case: 'x'}</c> evaluates <c>case</c> as an identifier lookup; a fixed
/// string key needs a string literal: <c>{'case': 'x'}</c>. See <c>Evaluation.Evaluator.Evaluate</c>'s
/// <c>MapExpr</c> case.</summary>
public sealed record MapEntry(Expr Key, Expr Value);
public sealed record MapExpr(IReadOnlyList<MapEntry> Entries, TextSpan Span) : Expr(Span);

public sealed record MemberAccessExpr(Expr Target, string Member, bool Optional, TextSpan Span) : Expr(Span);
public sealed record IndexExpr(Expr Target, Expr Index, TextSpan Span) : Expr(Span);
public sealed record CallExpr(Expr Callee, IReadOnlyList<Expr> Arguments, TextSpan Span) : Expr(Span);

public enum UnaryOperator { Not, Negate }
public sealed record UnaryExpr(UnaryOperator Operator, Expr Operand, TextSpan Span) : Expr(Span);

public enum BinaryOperator
{
    Add, Subtract, Multiply, Divide, Modulo,
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
    And, Or, In,
}
public sealed record BinaryExpr(BinaryOperator Operator, Expr Left, Expr Right, TextSpan Span) : Expr(Span);

/// <summary><c>a .. b</c> — used with <c>in</c> for range membership (AOL §6.3), e.g. <c>size(x) in 3..50</c>.</summary>
public sealed record RangeExpr(Expr Low, Expr High, TextSpan Span) : Expr(Span);

public sealed record TernaryExpr(Expr Condition, Expr WhenTrue, Expr WhenFalse, TextSpan Span) : Expr(Span);

public sealed record CoalesceExpr(Expr Left, Expr Right, TextSpan Span) : Expr(Span);

/// <summary>One <c>CaseName [(binding, ...)] -&gt; body</c> arm of a <see cref="MatchExpr"/> (AOL §5.4).</summary>
public sealed record MatchArm(string CaseName, IReadOnlyList<string> Bindings, Expr Body);

/// <summary><c>match subject { Case1 -&gt; expr1, Case2(x) -&gt; expr2, ... }</c>. Arms must be exhaustive over the matched union (AOL §5.4) — checked by name against declared <c>union</c>s, not by full type inference; see <see cref="Semantics.Checker"/>.</summary>
public sealed record MatchExpr(Expr Subject, IReadOnlyList<MatchArm> Arms, TextSpan Span) : Expr(Span);
