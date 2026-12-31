namespace AgentOS.Language.Evaluation;

/// <summary>
/// A runtime quantity value (<c>2 USD</c>, <c>128k tokens</c>, <c>80%</c> — AOL §3.3, ADR-0012).
/// Kept as a distinct type rather than collapsed into a plain number so AOL's unit-carrying
/// intent survives evaluation; dimension-checked arithmetic between units (adding USD to EUR,
/// say) is not implemented yet — see <see cref="Evaluator"/>'s arithmetic cases.
/// </summary>
public sealed record Quantity(decimal Number, string Unit)
{
    public override string ToString() => Unit == "%" ? $"{Number}%" : $"{Number} {Unit}";
}

/// <summary>A runtime evaluation error (AOL §6.1 expressions are meant to be total — this is thrown only for genuine misuse: an unbound identifier, a type mismatch, division by zero, or an unknown function/macro).</summary>
public sealed class EvaluationException(string message, Syntax.TextSpan span) : Exception(message)
{
    public Syntax.TextSpan Span { get; } = span;
}

/// <summary>
/// A chained variable scope. Macros (<see cref="Evaluator"/>'s <c>all</c>/<c>exists</c>/
/// <c>filter</c>/<c>map</c>) bind their loop variable in a child scope over the enclosing one,
/// so an inner expression can still see outer variables (ordinary lexical scoping).
/// </summary>
/// <param name="variables">The names of this scope.</param>
/// <param name="parent">The enclosing scope.</param>
/// <param name="steps">Limits the work of one evaluation. Taken from <paramref name="parent"/> when left out; without one there is no limit.</param>
public sealed class EvalContext(IReadOnlyDictionary<string, object?> variables, EvalContext? parent = null, EvalSteps? steps = null)
{
    private readonly EvalSteps? _steps = steps ?? parent?._steps;

    internal void CountSteps(long steps, Syntax.TextSpan span) => _steps?.Count(steps, span);

    public static EvalContext Empty { get; } = new(new Dictionary<string, object?>());

    public bool TryGet(string name, out object? value)
    {
        if (variables.TryGetValue(name, out value)) return true;
        return parent?.TryGet(name, out value) ?? false;
    }

    public EvalContext WithVariable(string name, object? value) =>
        new(new Dictionary<string, object?> { [name] = value }, this);
}

/// <summary>
/// How much work one evaluation may still do: a step for each expression node it visits and for each list item it reads. For a rule
/// that is run on text somebody else wrote, such as a model's answer, where nested macros over a long list would otherwise take time
/// without a useful limit. Use a new one for each evaluation.
/// </summary>
public sealed class EvalSteps(int limit)
{
    private long _left = limit;

    internal void Count(long steps, Syntax.TextSpan span)
    {
        _left -= steps;
        if (_left < 0) throw new EvaluationException("The expression takes too many steps", span);
    }
}
