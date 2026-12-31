using AgentOS.Language.Syntax;

namespace AgentOS.Language.Evaluation;

/// <summary>
/// The built-in functions this evaluator supports, callable either as a free function
/// (<c>size(x)</c>) or, with the target prepended as the first argument, in method-call style
/// (<c>x.size()</c>). Covers AOL §6.3's <c>size</c>, <c>contains</c>, <c>startsWith</c>,
/// <c>endsWith</c>, and the AOL-extension collection helpers <c>sum</c>/<c>min</c>/<c>max</c>/
/// <c>distinct</c>. Not implemented yet: <c>matches</c> (regex) and the <c>aol.decimal</c>/
/// quantity constructor functions ADR-0035 reserves for AOL's CEL extensions.
/// </summary>
public static class Functions
{
    public static bool IsBuiltIn(string name) =>
        name is "size" or "contains" or "startsWith" or "endsWith" or "sum" or "min" or "max" or "distinct";

    public static object? Invoke(string name, IReadOnlyList<object?> args, TextSpan span) => name switch
    {
        "size" => Size(Arg(args, 0, name, span), span),
        "contains" => StringOp(args, name, span, (s, a) => s.Contains(a, StringComparison.Ordinal)),
        "startsWith" => StringOp(args, name, span, (s, a) => s.StartsWith(a, StringComparison.Ordinal)),
        "endsWith" => StringOp(args, name, span, (s, a) => s.EndsWith(a, StringComparison.Ordinal)),
        "sum" => Sum(ListArg(args, 0, name, span), span),
        "min" => MinMax(ListArg(args, 0, name, span), span, wantMin: true),
        "max" => MinMax(ListArg(args, 0, name, span), span, wantMin: false),
        "distinct" => Distinct(ListArg(args, 0, name, span)),
        _ => throw new EvaluationException($"Unknown function '{name}'", span),
    };

    /// <summary>How many steps a call takes, for <see cref="EvalSteps"/>: what it reads, and for <c>distinct</c> what it compares.</summary>
    internal static long Steps(string name, IReadOnlyList<object?> args) => name switch
    {
        "size" => 0,
        "distinct" when args is [List<object?> list, ..] && !IsUniform(list) => (long)list.Count * list.Count / 2,
        _ => args.Sum(Evaluator.Length),
    };

    private static object? Arg(IReadOnlyList<object?> args, int i, string fn, TextSpan span) =>
        i < args.Count ? args[i] : throw new EvaluationException($"'{fn}' needs an argument", span);

    private static List<object?> ListArg(IReadOnlyList<object?> args, int i, string fn, TextSpan span) =>
        Arg(args, i, fn, span) switch
        {
            List<object?> list => list,
            var other => throw new EvaluationException($"'{fn}' needs a list, found {Evaluator.Describe(other)}", span),
        };

    private static object Size(object? v, TextSpan span) => v switch
    {
        string s => (long)s.Length,
        List<object?> l => (long)l.Count,
        Dictionary<string, object?> m => (long)m.Count,
        _ => throw new EvaluationException($"'size' needs a string, list or map, found {Evaluator.Describe(v)}", span),
    };

    private static bool StringOp(IReadOnlyList<object?> args, string fn, TextSpan span, Func<string, string, bool> op)
    {
        if (Arg(args, 0, fn, span) is not string subject)
            throw new EvaluationException($"'{fn}' needs a string subject, found {Evaluator.Describe(args.ElementAtOrDefault(0))}", span);
        if (Arg(args, 1, fn, span) is not string needle)
            throw new EvaluationException($"'{fn}' needs a string argument, found {Evaluator.Describe(args.ElementAtOrDefault(1))}", span);
        return op(subject, needle);
    }

    private static object Sum(List<object?> items, TextSpan span)
    {
        if (items.Count == 0) return 0L;
        if (items.All(i => i is long)) return items.Sum(i => (long)i!);
        return items.Sum(i => ToDecimal(i, span));
    }

    private static object MinMax(List<object?> items, TextSpan span, bool wantMin)
    {
        if (items.Count == 0) throw new EvaluationException($"'{(wantMin ? "min" : "max")}' needs a non-empty list", span);
        if (items.All(i => i is long))
            return wantMin ? items.Min(i => (long)i!) : items.Max(i => (long)i!);
        return wantMin
            ? items.Select(i => ToDecimal(i, span)).Min()
            : items.Select(i => ToDecimal(i, span)).Max();
    }

    private static decimal ToDecimal(object? v, TextSpan span) => v switch
    {
        long l => l,
        decimal d => d,
        _ => throw new EvaluationException($"Expected a number in the list, found {Evaluator.Describe(v)}", span),
    };

    /// <summary>Items whose equality a hash set decides just as <see cref="Evaluator.ValuesEqual"/> does.</summary>
    private static bool IsUniform(List<object?> items) =>
        items.All(i => i is long or decimal) || items.All(i => i is string) || items.All(i => i is Quantity);

    private static List<object?> Distinct(List<object?> items)
    {
        if (IsUniform(items))
        {
            var known = new HashSet<object>();
            return items.Where(item => known.Add(item is long l ? (decimal)l : item!)).ToList();
        }

        var result = new List<object?>();
        foreach (var item in items)
            if (!result.Any(existing => Evaluator.ValuesEqual(existing, item)))
                result.Add(item);
        return result;
    }
}
