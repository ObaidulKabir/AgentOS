using AgentOS.Language.Ast;

namespace AgentOS.Language.Evaluation;

/// <summary>
/// A tree-walking evaluator for the AOL expression AST (AOL §6, ADR-0035 — Agent OS owns this,
/// not a third-party CEL library). Runtime values are plain CLR types: <see cref="long"/>,
/// <see cref="decimal"/>, <see cref="string"/>, <see cref="bool"/>, <c>null</c>,
/// <see cref="List{Object}"/>, <see cref="Dictionary{TKey,TValue}"/> (string-keyed, used both
/// for CEL map literals and as the only "member access" target supported so far — there is no
/// typed record/struct runtime representation yet, so <c>a.b</c> where <c>a</c> is anything but
/// a dictionary is an <see cref="EvaluationException"/>, not a silent null), and
/// <see cref="Quantity"/>.
///
/// CEL macros (<c>all</c>/<c>exists</c>/<c>filter</c>/<c>map</c>) are real CEL comprehensions
/// that reference implementations expand into dedicated AST nodes during parsing. This parser
/// does not do that yet (<see cref="Ast.Expressions"/> has no comprehension node), so this
/// evaluator special-cases them structurally instead: a <see cref="CallExpr"/> on a
/// <see cref="MemberAccessExpr"/> whose member name is a macro name and whose first argument is
/// a bare <see cref="IdentifierExpr"/> is recognized as a macro at evaluation time. This gives
/// the same result for ordinary use but means macro bodies are not visible to static cost
/// estimation or the checker the way a real comprehension node would be — a known gap, not a
/// silent approximation.
/// </summary>
public static class Evaluator
{
    private static readonly HashSet<string> MacroNames = ["all", "exists", "exists_one", "filter", "map"];

    public static object? Evaluate(Expr expr, EvalContext context)
    {
        context.CountSteps(1, expr.Span);
        return Work(expr, context);
    }

    private static object? Work(Expr expr, EvalContext context) => expr switch
    {
        IntLiteralExpr e => e.Value,
        DecimalLiteralExpr e => e.Value,
        StringLiteralExpr e => e.Value,
        BoolLiteralExpr e => e.Value,
        NullLiteralExpr => null,
        QuantityLiteralExpr e => new Quantity(e.Number, e.Unit),
        IdentifierExpr e => EvalIdentifier(e, context),
        ListExpr e => e.Elements.Select(el => Evaluate(el, context)).ToList(),
        MapExpr e => e.Entries.ToDictionary(kv => Stringify(Evaluate(kv.Key, context), e.Span), kv => Evaluate(kv.Value, context)),
        UnaryExpr e => EvalUnary(e, context),
        BinaryExpr e => EvalBinary(e, context),
        TernaryExpr e => IsTruthy(Evaluate(e.Condition, context), e.Span) ? Evaluate(e.WhenTrue, context) : Evaluate(e.WhenFalse, context),
        CoalesceExpr e => Evaluate(e.Left, context) ?? Evaluate(e.Right, context),
        IndexExpr e => EvalIndex(e, context),
        MemberAccessExpr e => EvalMemberAccess(e, context),
        CallExpr e => EvalCall(e, context),
        MatchExpr e => EvalMatch(e, context),
        RangeExpr => throw new EvaluationException("A range (a..b) is only meaningful as the right-hand side of 'in'", expr.Span),
        _ => throw new EvaluationException($"Unsupported expression node {expr.GetType().Name}", expr.Span),
    };

    private static object? EvalIdentifier(IdentifierExpr e, EvalContext context)
    {
        if (context.TryGet(e.Name, out var value)) return value;
        throw new EvaluationException($"Unbound identifier '{e.Name}'", e.Span);
    }

    private static object? EvalUnary(UnaryExpr e, EvalContext context)
    {
        var operand = Evaluate(e.Operand, context);
        return e.Operator switch
        {
            UnaryOperator.Not => !IsTruthy(operand, e.Span),
            UnaryOperator.Negate => Negate(operand, e.Span),
            _ => throw new EvaluationException("Unknown unary operator", e.Span),
        };
    }

    private static object Negate(object? v, Syntax.TextSpan span) => v switch
    {
        long l => -l,
        decimal d => -d,
        Quantity q => q with { Number = -q.Number },
        _ => throw new EvaluationException($"Cannot negate {Describe(v)}", span),
    };

    private static object? EvalBinary(BinaryExpr e, EvalContext context)
    {
        // Logical operators short-circuit; everything else evaluates both sides eagerly.
        if (e.Operator == BinaryOperator.And) return IsTruthy(Evaluate(e.Left, context), e.Span) && IsTruthy(Evaluate(e.Right, context), e.Span);
        if (e.Operator == BinaryOperator.Or) return IsTruthy(Evaluate(e.Left, context), e.Span) || IsTruthy(Evaluate(e.Right, context), e.Span);

        var left = Evaluate(e.Left, context);

        if (e.Operator == BinaryOperator.In)
            return EvalIn(left, e.Right, context, e.Span);

        var right = Evaluate(e.Right, context);
        context.CountSteps(Length(left) + Length(right), e.Span);

        return e.Operator switch
        {
            BinaryOperator.Add => Add(left, right, e.Span),
            BinaryOperator.Subtract => Arithmetic(left, right, e.Span, (a, b) => a - b, (a, b) => a - b),
            BinaryOperator.Multiply => Multiply(left, right, e.Span),
            BinaryOperator.Divide => Divide(left, right, e.Span),
            BinaryOperator.Modulo => Modulo(left, right, e.Span),
            BinaryOperator.Equal => ValuesEqual(left, right),
            BinaryOperator.NotEqual => !ValuesEqual(left, right),
            BinaryOperator.Less => Compare(left, right, e.Span) < 0,
            BinaryOperator.LessOrEqual => Compare(left, right, e.Span) <= 0,
            BinaryOperator.Greater => Compare(left, right, e.Span) > 0,
            BinaryOperator.GreaterOrEqual => Compare(left, right, e.Span) >= 0,
            _ => throw new EvaluationException("Unknown binary operator", e.Span),
        };
    }

    private static object? EvalIn(object? left, Expr rightExpr, EvalContext context, Syntax.TextSpan span)
    {
        if (rightExpr is RangeExpr range)
        {
            var low = Evaluate(range.Low, context);
            var high = Evaluate(range.High, context);
            return Compare(left, low, span) >= 0 && Compare(left, high, span) <= 0;
        }

        var right = Evaluate(rightExpr, context);
        context.CountSteps(Length(right), span);
        return right switch
        {
            List<object?> list => list.Any(item => ValuesEqual(item, left)),
            Dictionary<string, object?> map => left is string s && map.ContainsKey(s),
            _ => throw new EvaluationException($"'in' needs a list, map or range on the right, found {Describe(right)}", span),
        };
    }

    private static object Add(object? left, object? right, Syntax.TextSpan span)
    {
        if (left is string ls && right is string rs) return ls + rs;
        if (left is List<object?> ll && right is List<object?> rl) return ll.Concat(rl).ToList();
        return Arithmetic(left, right, span, (a, b) => a + b, (a, b) => a + b);
    }

    private static object Multiply(object? left, object? right, Syntax.TextSpan span)
    {
        if (left is Quantity lq && IsPlainNumber(right)) return lq with { Number = lq.Number * ToDecimal(right, span) };
        if (right is Quantity rq && IsPlainNumber(left)) return rq with { Number = rq.Number * ToDecimal(left, span) };
        return Arithmetic(left, right, span, (a, b) => a * b, (a, b) => a * b);
    }

    private static object Divide(object? left, object? right, Syntax.TextSpan span)
    {
        if (left is Quantity lq && IsPlainNumber(right))
        {
            var divisor = ToDecimal(right, span);
            if (divisor == 0) throw new EvaluationException("Division by zero", span);
            return lq with { Number = lq.Number / divisor };
        }
        return Arithmetic(left, right, span,
            (a, b) => b == 0 ? throw new EvaluationException("Division by zero", span) : a / b,
            (a, b) => b == 0 ? throw new EvaluationException("Division by zero", span) : a / b);
    }

    private static object Modulo(object? left, object? right, Syntax.TextSpan span) =>
        Arithmetic(left, right, span,
            (a, b) => b == 0 ? throw new EvaluationException("Division by zero", span) : a % b,
            (a, b) => b == 0 ? throw new EvaluationException("Division by zero", span) : a % b);

    /// <summary>Quantities arithmetic-combine only with another quantity of the <em>same unit</em> (ADR-0012 dimension checking); plain numbers promote long→decimal only when one side is already decimal.</summary>
    private static object Arithmetic(object? left, object? right, Syntax.TextSpan span, Func<long, long, long> onLong, Func<decimal, decimal, decimal> onDecimal)
    {
        if (left is Quantity lq && right is Quantity rq)
        {
            if (lq.Unit != rq.Unit)
                throw new EvaluationException($"Cannot combine quantities of different units ('{lq.Unit}' and '{rq.Unit}')", span);
            return lq with { Number = onDecimal(lq.Number, rq.Number) };
        }
        if (left is Quantity or Quantity && (right is Quantity) != (left is Quantity))
            throw new EvaluationException("Cannot combine a quantity with a plain number using this operator", span);

        if (left is long ll && right is long rl) return onLong(ll, rl);
        if (IsPlainNumber(left) && IsPlainNumber(right)) return onDecimal(ToDecimal(left, span), ToDecimal(right, span));

        throw new EvaluationException($"Cannot apply an arithmetic operator to {Describe(left)} and {Describe(right)}", span);
    }

    private static bool IsPlainNumber(object? v) => v is long or decimal;

    private static decimal ToDecimal(object? v, Syntax.TextSpan span) => v switch
    {
        long l => l,
        decimal d => d,
        _ => throw new EvaluationException($"Expected a number, found {Describe(v)}", span),
    };

    private static int Compare(object? left, object? right, Syntax.TextSpan span)
    {
        if (left is Quantity lq && right is Quantity rq)
        {
            if (lq.Unit != rq.Unit) throw new EvaluationException($"Cannot compare quantities of different units ('{lq.Unit}' and '{rq.Unit}')", span);
            return lq.Number.CompareTo(rq.Number);
        }
        if (IsPlainNumber(left) && IsPlainNumber(right)) return ToDecimal(left, span).CompareTo(ToDecimal(right, span));
        if (left is string ls && right is string rs) return string.CompareOrdinal(ls, rs);
        throw new EvaluationException($"Cannot compare {Describe(left)} and {Describe(right)}", span);
    }

    internal static bool ValuesEqual(object? left, object? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (IsPlainNumber(left) && IsPlainNumber(right)) return ToDecimal(left, default) == ToDecimal(right, default);
        if (left is Quantity lq && right is Quantity rq) return lq.Unit == rq.Unit && lq.Number == rq.Number;
        if (left is List<object?> ll && right is List<object?> rl) return ll.Count == rl.Count && ll.Zip(rl, ValuesEqual).All(x => x);
        return left.Equals(right);
    }

    private static bool IsTruthy(object? v, Syntax.TextSpan span) => v switch
    {
        bool b => b,
        _ => throw new EvaluationException($"Expected a boolean, found {Describe(v)}", span),
    };

    private static object? EvalIndex(IndexExpr e, EvalContext context)
    {
        var target = Evaluate(e.Target, context);
        var index = Evaluate(e.Index, context);
        return target switch
        {
            List<object?> list when index is long i => i >= 0 && i < list.Count
                ? list[(int)i]
                : throw new EvaluationException($"Index {i} is out of range for a list of {list.Count}", e.Span),
            Dictionary<string, object?> map when index is string key => map.TryGetValue(key, out var v)
                ? v
                : throw new EvaluationException($"Key '{key}' not found", e.Span),
            _ => throw new EvaluationException($"Cannot index {Describe(target)} with {Describe(index)}", e.Span),
        };
    }

    private static object? EvalMemberAccess(MemberAccessExpr e, EvalContext context)
    {
        var target = Evaluate(e.Target, context);
        if (target is null)
        {
            if (e.Optional) return null;
            throw new EvaluationException($"Cannot access member '{e.Member}' of null", e.Span);
        }
        if (target is Dictionary<string, object?> map)
        {
            if (map.TryGetValue(e.Member, out var v)) return v;
            if (e.Optional) return null;
            throw new EvaluationException($"Field '{e.Member}' not found", e.Span);
        }
        throw new EvaluationException(
            $"Cannot access member '{e.Member}' of {Describe(target)} — only map values support member access so far", e.Span);
    }

    private static object? EvalCall(CallExpr e, EvalContext context)
    {
        if (e.Callee is MemberAccessExpr member)
        {
            if (MacroNames.Contains(member.Member))
                return EvalMacro(member.Member, member.Target, e.Arguments, context, e.Span);

            var target = Evaluate(member.Target, context);
            var args = new List<object?> { target };
            args.AddRange(e.Arguments.Select(a => Evaluate(a, context)));
            context.CountSteps(Functions.Steps(member.Member, args), e.Span);
            return Functions.Invoke(member.Member, args, e.Span);
        }

        if (e.Callee is IdentifierExpr id)
        {
            var args = e.Arguments.Select(a => Evaluate(a, context)).ToList();
            context.CountSteps(Functions.Steps(id.Name, args), e.Span);
            return Functions.Invoke(id.Name, args, e.Span);
        }

        throw new EvaluationException("Only a plain function name or a member call can be invoked", e.Span);
    }

    /// <summary>
    /// A union value (AOL §5.4) at runtime is a tagged map: a <see cref="Dictionary{String,Object}"/>
    /// with a string <c>"case"</c> key naming which case it is, and its other keys holding the
    /// case's fields by name. This reuses the existing map runtime type rather than introducing a
    /// separate union-value representation, and needs no compile-time knowledge of a declared
    /// union's field order: each arm's bindings are looked up by name directly on the map, so
    /// <c>Rejected(reason) -> reason</c> binds <c>reason</c> to <c>subject["reason"]</c>.
    /// </summary>
    private static object? EvalMatch(MatchExpr e, EvalContext context)
    {
        var subject = Evaluate(e.Subject, context);
        if (subject is not Dictionary<string, object?> record)
            throw new EvaluationException($"'match' needs a tagged record (a map with a 'case' field), found {Describe(subject)}", e.Span);
        if (!record.TryGetValue("case", out var caseTagValue) || caseTagValue is not string caseTag)
            throw new EvaluationException("'match' subject has no string 'case' field naming which case it is", e.Span);

        var arm = e.Arms.FirstOrDefault(a => a.CaseName == caseTag)
            ?? throw new EvaluationException($"'match' has no arm for case '{caseTag}'", e.Span);

        var armContext = context;
        foreach (var binding in arm.Bindings)
        {
            if (!record.TryGetValue(binding, out var value))
                throw new EvaluationException($"Case '{caseTag}' has no field '{binding}' to bind", e.Span);
            armContext = armContext.WithVariable(binding, value);
        }
        return Evaluate(arm.Body, armContext);
    }

    private static object? EvalMacro(string macro, Expr targetExpr, IReadOnlyList<Expr> args, EvalContext context, Syntax.TextSpan span)
    {
        if (args.Count != 2 || args[0] is not IdentifierExpr loopVar)
            throw new EvaluationException($"'{macro}' needs a loop variable and a body, e.g. xs.{macro}(x, <expr>)", span);

        var source = Evaluate(targetExpr, context);
        var items = source switch
        {
            List<object?> list => list,
            Dictionary<string, object?> map => map.Keys.Cast<object?>().ToList(),
            _ => throw new EvaluationException($"'{macro}' needs a list or map, found {Describe(source)}", span),
        };
        var body = args[1];

        switch (macro)
        {
            case "all":
                return items.All(item => IsTruthy(Evaluate(body, context.WithVariable(loopVar.Name, item)), span));
            case "exists":
                return items.Any(item => IsTruthy(Evaluate(body, context.WithVariable(loopVar.Name, item)), span));
            case "exists_one":
                return items.Count(item => IsTruthy(Evaluate(body, context.WithVariable(loopVar.Name, item)), span)) == 1;
            case "filter":
                return items.Where(item => IsTruthy(Evaluate(body, context.WithVariable(loopVar.Name, item)), span)).ToList();
            case "map":
                return items.Select(item => Evaluate(body, context.WithVariable(loopVar.Name, item))).ToList();
            default:
                throw new EvaluationException($"Unknown macro '{macro}'", span);
        }
    }

    /// <summary>How many steps it takes to read a value once. A step reads one item, or a piece of text.</summary>
    internal static long Length(object? v) => v switch
    {
        List<object?> list => list.Count,
        string s => s.Length / 64,
        _ => 0,
    };

    private static string Stringify(object? v, Syntax.TextSpan span) => v switch
    {
        string s => s,
        _ => throw new EvaluationException($"Map keys must be strings, found {Describe(v)}", span),
    };

    internal static string Describe(object? v) => v switch
    {
        null => "null",
        List<object?> => "a list",
        Dictionary<string, object?> => "a map",
        Quantity q => $"the quantity {q}",
        _ => $"{v.GetType().Name} '{v}'",
    };
}
