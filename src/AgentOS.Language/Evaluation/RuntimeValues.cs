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
public sealed class EvalContext(IReadOnlyDictionary<string, object?> variables, EvalContext? parent = null)
{
    public static EvalContext Empty { get; } = new(new Dictionary<string, object?>());

    public bool TryGet(string name, out object? value)
    {
        if (variables.TryGetValue(name, out value)) return true;
        return parent?.TryGet(name, out value) ?? false;
    }

    public EvalContext WithVariable(string name, object? value) =>
        new(new Dictionary<string, object?> { [name] = value }, this);
}
