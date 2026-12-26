using AgentOS.Language.Ast;

namespace AgentOS.Language.Evaluation;

public sealed record TestResult(string Description, bool Passed, string? FailureReason);

/// <summary>
/// Runs a module's <c>test</c> declarations (AOL §12.3) for <c>aos test</c>. Each <c>given</c>
/// either calls <c>fixture("path")</c> (resolved relative to <paramref name="sourceDirectory"/>
/// and loaded by <see cref="FixtureLoader"/>) or is evaluated by <see cref="Evaluator"/> like
/// any other expression. Each <c>expect</c> must evaluate to <c>true</c>.
/// </summary>
public static class TestRunner
{
    /// <summary>Tests share no state and the evaluator is pure, so they run in parallel; results keep declaration order.</summary>
    public static List<TestResult> Run(ModuleFile module, string sourceDirectory) => Run(module, sourceDirectory, null);

    /// <summary>Allows a caller to validate fixture paths before the runner opens them.</summary>
    public static List<TestResult> Run(ModuleFile module, string sourceDirectory, Func<string, string>? resolveFixturePath) =>
        module.Declarations.OfType<TestDecl>()
            .AsParallel()
            .AsOrdered()
            .Select(t => RunOne(t, sourceDirectory, resolveFixturePath))
            .ToList();

    private static TestResult RunOne(TestDecl test, string sourceDirectory, Func<string, string>? resolveFixturePath)
    {
        var bindings = new Dictionary<string, object?>();
        try
        {
            foreach (var given in test.Givens)
                bindings[given.Name] = EvaluateGiven(given, bindings, sourceDirectory, resolveFixturePath);

            var context = new EvalContext(bindings);
            foreach (var expect in test.Expects)
            {
                var result = Evaluator.Evaluate(expect.Condition, context);
                if (result is not true)
                    return new TestResult(test.Description, false,
                        $"expect {Formatting.ExprPrinter.Print(expect.Condition)} — evaluated to {Evaluator.Describe(result)}, not true");
            }
            return new TestResult(test.Description, true, null);
        }
        catch (Exception ex) when (ex is EvaluationException or FileNotFoundException or System.Text.Json.JsonException)
        {
            return new TestResult(test.Description, false, ex.Message);
        }
    }

    private static object? EvaluateGiven(GivenStmt given, Dictionary<string, object?> bindings,
        string sourceDirectory, Func<string, string>? resolveFixturePath)
    {
        if (given.Value is CallExpr { Callee: IdentifierExpr { Name: "fixture" }, Arguments: [StringLiteralExpr pathLiteral] })
            return FixtureLoader.LoadJson(resolveFixturePath is null
                ? Path.Combine(sourceDirectory, pathLiteral.Value)
                : resolveFixturePath(pathLiteral.Value));

        return Evaluator.Evaluate(given.Value, new EvalContext(bindings));
    }
}
