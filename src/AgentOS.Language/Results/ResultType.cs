using System.Diagnostics.CodeAnalysis;
using AgentOS.Language.Csm;

namespace AgentOS.Language.Results;

/// <summary>
/// A type that a capability returns, ready to be asked of a model and checked in its answer (ADR-0065). It is made from the compiled
/// module alone, has no state, and gives the same result for the same answer every time.
/// </summary>
/// <remarks>The check proves the shape of an answer, never that it is true.</remarks>
public sealed class ResultType
{
    /// <summary>The most problems, and the most undeclared fields, that one check names.</summary>
    public const int MaxProblems = 10;

    /// <summary>How deep an answer may be nested.</summary>
    public const int MaxDepth = 64;

    private readonly Slot _slot;

    private ResultType(Slot slot)
    {
        _slot = slot;
        IsPlainText = slot is { IsOptional: false, Rules.Count: 0, Shape: ScalarShape { Name: "Text" } };
        IsJson = slot.IsOptional || !ResultChecker.IsWrittenAsText(slot.Shape);
        Schema = ResultSchema.Of(slot);
    }

    /// <summary>The type is <c>Text</c>, or another name for it without a rule: every answer fits and is published as it is.</summary>
    public bool IsPlainText { get; }

    /// <summary>
    /// What is published is JSON. False for a result that is one bare text, such as <c>-> Date</c>: that is written without quotation marks.
    /// </summary>
    public bool IsJson { get; }

    /// <summary>The type as a JSON schema, with each <c>where</c> rule in a description.</summary>
    public string Schema { get; }

    /// <summary>
    /// Makes the result type for <paramref name="type"/>. False when no answer can have the type, or when the module's own declaration is
    /// at fault, such as a field named twice or a default that does not fit; <paramref name="reason"/> then says why.
    /// </summary>
    public static bool TryCreate(
        CompiledModule module, CsmTypeRef type, [NotNullWhen(true)] out ResultType? result, [NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(type);
        try
        {
            result = new ResultType(ResultTypeBuilder.Build(module, type));
            reason = null;
            return true;
        }
        catch (ResultTypeException ex)
        {
            result = null;
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>Checks a model's final answer. One pair of code-block marks around JSON is removed; JSON is not searched for inside prose.</summary>
    public ResultCheck Check(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return IsPlainText ? new ResultCheck(answer, [], []) : ResultChecker.Check(_slot, IsJson, answer);
    }

    /// <summary>A published result as text for a person, a judge or a built-in check.</summary>
    /// <exception cref="ArgumentException">The text was not published by <see cref="Check"/> for this type.</exception>
    public string ReadableText(string published)
    {
        ArgumentNullException.ThrowIfNull(published);
        return IsJson ? ReadableResult.Of(_slot, published) : published;
    }
}
