namespace AgentOS.Language.Results;

/// <summary>
/// One reason why an answer does not fit its declared type: where, what was expected and what was found. What the model wrote is cut
/// to <see cref="JsonText.QuotedLength"/> characters and has its line breaks escaped, but it is still the model's text: treat it as data.
/// </summary>
/// <param name="Path">The field, such as <c>lines[2].amount</c>. Positions count from 0. Empty for the answer as a whole.</param>
public sealed record ResultProblem(string Path, string Expected, string Found)
{
    public override string ToString() => $"{(Path.Length == 0 ? "the answer" : Path)}: expected {Expected}, found {Found}";
}

/// <summary>The outcome of <see cref="ResultType.Check"/>.</summary>
/// <param name="Published">
/// What to publish, in the one fixed way of writing it: declared field order, defaults filled in, absent fields left out. Null when the
/// answer does not fit.
/// </param>
/// <param name="Problems">Why the answer does not fit, at most <see cref="ResultType.MaxProblems"/>. Empty when it fits.</param>
/// <param name="UndeclaredFields">
/// Fields the type does not have. They are not published. Each is named once, without positions, such as <c>lines[].note</c>, and at
/// most <see cref="ResultType.MaxProblems"/> are named.
/// </param>
public sealed record ResultCheck(string? Published, IReadOnlyList<ResultProblem> Problems, IReadOnlyList<string> UndeclaredFields)
{
    public bool Fits => Published is not null;
}
