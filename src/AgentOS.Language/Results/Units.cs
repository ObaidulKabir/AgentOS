using AgentOS.Language.Ast;
using AgentOS.Language.Evaluation;

namespace AgentOS.Language.Results;

/// <summary>
/// Units of time and size in one common unit, so that a rule such as <c>wait &lt;= 1 hour</c> can judge the answer <c>30 min</c>. The
/// evaluator compares only quantities of the same unit.
/// </summary>
internal static class Units
{
    public static bool IsTime(string unit) => TimeFactor(unit) > 0;

    public static bool IsSize(string unit) => SizeFactor(unit) > 0;

    /// <summary>The same amount in milliseconds or bytes. Any other unit, such as a currency, stays as it is.</summary>
    /// <exception cref="OverflowException">The amount is too large.</exception>
    public static Quantity Common(Quantity quantity) =>
        TimeFactor(quantity.Unit) is > 0 and var time ? new Quantity(quantity.Number * time, "ms")
        : SizeFactor(quantity.Unit) is > 0 and var size ? new Quantity(quantity.Number * size, "B")
        : quantity;

    /// <summary>The same expression with every quantity in it in the common unit.</summary>
    /// <exception cref="OverflowException">An amount is too large.</exception>
    public static Expr Common(Expr expr) => expr switch
    {
        QuantityLiteralExpr e => Common(new Quantity(e.Number, e.Unit)) is var q ? e with { Number = q.Number, Unit = q.Unit } : e,
        ListExpr e => e with { Elements = [.. e.Elements.Select(Common)] },
        MapExpr e => e with { Entries = [.. e.Entries.Select(entry => new MapEntry(Common(entry.Key), Common(entry.Value)))] },
        MemberAccessExpr e => e with { Target = Common(e.Target) },
        IndexExpr e => e with { Target = Common(e.Target), Index = Common(e.Index) },
        CallExpr e => e with { Callee = Common(e.Callee), Arguments = [.. e.Arguments.Select(Common)] },
        UnaryExpr e => e with { Operand = Common(e.Operand) },
        BinaryExpr e => e with { Left = Common(e.Left), Right = Common(e.Right) },
        RangeExpr e => e with { Low = Common(e.Low), High = Common(e.High) },
        TernaryExpr e => e with { Condition = Common(e.Condition), WhenTrue = Common(e.WhenTrue), WhenFalse = Common(e.WhenFalse) },
        CoalesceExpr e => e with { Left = Common(e.Left), Right = Common(e.Right) },
        MatchExpr e => e with { Subject = Common(e.Subject), Arms = [.. e.Arms.Select(arm => arm with { Body = Common(arm.Body) })] },
        _ => expr,
    };

    private static decimal TimeFactor(string unit) => unit switch
    {
        "ms" => 1,
        "sec" or "second" or "seconds" => 1_000,
        "min" or "minute" or "minutes" => 60_000,
        "hour" or "hours" => 3_600_000,
        "day" or "days" => 86_400_000,
        _ => 0,
    };

    // KB is 1024 bytes, as in the limits of workspaces and commands.
    private static decimal SizeFactor(string unit) => unit switch
    {
        "B" => 1,
        "KB" or "KiB" => 1024,
        "MB" or "MiB" => 1024 * 1024,
        "GB" or "GiB" => 1024 * 1024 * 1024,
        _ => 0,
    };
}
