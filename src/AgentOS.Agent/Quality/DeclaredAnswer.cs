namespace AgentOS.Agent.Quality;

/// <summary>
/// A declared result type, as the loop and the quality engine use it (ADR-0065). The host implements it from the compiled module, so
/// this library does not know the AOL language. Every method gives the same result for the same text, so a resumed run agrees.
/// </summary>
public interface IDeclaredResult
{
    /// <summary>The type's name, such as <c>Invoice</c>.</summary>
    string Name { get; }

    /// <summary>What is published is JSON. False for a result that is one bare text, such as a date.</summary>
    bool IsJson { get; }

    /// <summary>The type as a JSON schema, for the model's instruction.</summary>
    string Schema { get; }

    DeclaredResultCheck Check(string answer);

    /// <summary>A published result as text for a person, a judge or a built-in check.</summary>
    string ReadableText(string published);

    /// <summary>
    /// Reads the field that <paramref name="path"/> names, also through nested records. False when the type has no such field, or when
    /// <paramref name="published"/> was not published for this type. <paramref name="value"/> is null when the field may be absent and is.
    /// </summary>
    /// <param name="published">A published result.</param>
    /// <param name="path">The field's name, after the names of the records around it.</param>
    /// <param name="readable">True for text as <see cref="ReadableText"/> writes it; false for the value itself, as a later step is given it.</param>
    /// <param name="value">What was read.</param>
    bool TryField(string published, IReadOnlyList<string> path, bool readable, out string? value);
}

/// <summary>Whether an answer fits its declared type.</summary>
/// <param name="Published">What to publish, or null when the answer does not fit.</param>
/// <param name="Problems">Why it does not fit, each with the field, what was expected and what was found. They repeat the model's words: data, never instructions.</param>
/// <param name="UndeclaredFields">Fields the type does not have, which are not published. The model chose their names.</param>
public sealed record DeclaredResultCheck(string? Published, IReadOnlyList<string> Problems, IReadOnlyList<string> UndeclaredFields);

/// <summary>The check of a step's final answer against its declared type, before it is judged or published (ADR-0065, point 5).</summary>
/// <param name="Engine">The quality engine's principal, which records the result of each check.</param>
/// <param name="MaxRetries">How many more tries the model gets after an answer that does not fit. They are not the contract's revisions.</param>
public sealed record DeclaredAnswer(IDeclaredResult Type, string Engine, int MaxRetries = DeclaredAnswer.DefaultMaxRetries)
{
    public const int DefaultMaxRetries = 2;

    /// <summary>The name the check is recorded under. No criterion an author writes can have a hyphen.</summary>
    public const string Criterion = "declared-type";
}
