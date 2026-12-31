using AgentOS.Language.Ast;

namespace AgentOS.Language.Semantics;

/// <summary>References the runtime can supply to an acceptance contract (ADR-0063).</summary>
public static class ContractReferences
{
    public static string? WorkOutput(Expr expression) =>
        expression is MemberAccessExpr { Target: IdentifierExpr work, Member: "output", Optional: false } ? work.Name : null;

    /// <summary>
    /// The work item, and the field of its result, that <paramref name="expression"/> names: <c>read.output.supplier.name</c> (ADR-0065,
    /// point 7). The path is empty for the whole result. Null for any other expression.
    /// </summary>
    public static (string Work, IReadOnlyList<string> Path)? WorkField(Expr expression) =>
        FieldPath(expression) is { Path: ["output", ..] } named ? (named.Root, named.Path.Skip(1).ToArray()) : null;

    /// <summary>A name, and the fields read from it with plain dots: <c>subject.supplier.name</c>. Null for any other expression.</summary>
    public static (string Root, IReadOnlyList<string> Path)? FieldPath(Expr expression)
    {
        var path = new List<string>();
        while (expression is MemberAccessExpr { Optional: false } member)
        {
            path.Insert(0, member.Member);
            expression = member.Target;
        }

        return expression is IdentifierExpr root ? (root.Name, path) : null;
    }

    public static bool IsExecutionInput(Expr expression, string? input) =>
        input is not null && expression is IdentifierExpr name && name.Name == input;

    public static string? ExecutionInput(IEnumerable<string> inputsWithoutDefault)
    {
        var candidates = inputsWithoutDefault.Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    // A work gate runs before its own artifact is published, so it reads other work outputs only.
    // Its current draft is already available through the contract's implicit 'subject'.
    internal static IEnumerable<string> WorkGateDependencies(WorkDecl work) =>
        work.AcceptContract is CallExpr call
            ? call.Arguments.Select(WorkOutput).OfType<string>().Where(name => name != work.Name)
            : [];
}
