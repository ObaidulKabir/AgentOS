using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Syntax;

namespace AgentOS.EventFabric;

/// <summary>
/// A compiled <c>where</c> guard on an AOL reaction (ADR-0035, ADR-0047). Guards are checked at
/// deployment time against the variables and functions the runtime binds (<c>event</c> and the
/// scope constant <c>execution</c>). A guard the runtime cannot evaluate is reported at deployment
/// and compiled as unmatchable: it always returns <c>false</c> and is never treated as <c>true</c>.
/// </summary>
public sealed class ReactionGuard
{
    private static readonly HashSet<string> MacroNames = ["all", "exists", "exists_one", "filter", "map"];

    private readonly Expr? _expr;

    private ReactionGuard(string? source, Expr? expr, bool isEvaluable, string? error)
    {
        Source = source;
        _expr = expr;
        IsEvaluable = isEvaluable;
        Error = error;
    }

    /// <summary>Matches every event of the reaction's event pattern (no <c>where</c> clause).</summary>
    public static ReactionGuard Always { get; } = new(null, null, isEvaluable: true, null);

    public string? Source { get; }

    public bool IsEvaluable { get; }

    public string? Error { get; }

    /// <summary>A guard the runtime cannot evaluate; always returns <c>false</c>.</summary>
    public static ReactionGuard Unmatchable(string source, string reason) =>
        new(source, null, isEvaluable: false, reason);

    /// <summary>
    /// Parses and validates <paramref name="whereSource"/> against what the runtime binds.
    /// Returns a non-null warning whenever the guard cannot be evaluated.
    /// </summary>
    public static (ReactionGuard Guard, string? Warning) Compile(string? whereSource)
    {
        if (string.IsNullOrWhiteSpace(whereSource))
        {
            return (Always, null);
        }

        var diagnostics = new DiagnosticBag();
        var expr = Parser.ParseStandaloneExpression(whereSource, diagnostics);
        if (diagnostics.HasErrors)
        {
            var reason = diagnostics.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error).Message;
            return (Unmatchable(whereSource, reason), reason);
        }

        if (!TryValidate(expr, new HashSet<string>(StringComparer.Ordinal), out var problem))
        {
            return (Unmatchable(whereSource, problem!), problem);
        }

        return (new ReactionGuard(whereSource, expr, isEvaluable: true, null), null);
    }

    /// <summary>
    /// Evaluates the guard against <paramref name="ev"/>. Un-evaluable guards, missing fields,
    /// runtime evaluation errors, and non-boolean results all fail closed (<c>false</c>).
    /// </summary>
    public bool Matches(EventEnvelope ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        if (!IsEvaluable)
        {
            return false;
        }

        if (_expr is null)
        {
            return true;
        }

        var context = new EvalContext(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["event"] = BuildEventMap(ev),
            ["execution"] = "execution",
        });

        try
        {
            return Evaluator.Evaluate(_expr, context) is true;
        }
        catch (EvaluationException)
        {
            return false;
        }
    }

    private static bool TryValidate(Expr expr, HashSet<string> locals, out string? problem)
    {
        problem = null;
        switch (expr)
        {
            case IntLiteralExpr:
            case DecimalLiteralExpr:
            case StringLiteralExpr:
            case BoolLiteralExpr:
            case NullLiteralExpr:
            case QuantityLiteralExpr:
                return true;

            case IdentifierExpr id:
                if (locals.Contains(id.Name) || id.Name is "event" or "execution")
                {
                    return true;
                }

                problem = $"'{id.Name}' is not bound at runtime";
                return false;

            case MemberAccessExpr member:
                if (member.Target is IdentifierExpr targetId && targetId.Name == "execution" && !locals.Contains("execution"))
                {
                    problem = "'execution' is a scope constant here and its state fields are not bound at runtime";
                    return false;
                }

                return TryValidate(member.Target, locals, out problem);

            case IndexExpr index:
                return TryValidate(index.Target, locals, out problem) && TryValidate(index.Index, locals, out problem);

            case CallExpr call:
                return TryValidateCall(call, locals, out problem);

            case UnaryExpr unary:
                return TryValidate(unary.Operand, locals, out problem);

            case BinaryExpr binary:
                return TryValidate(binary.Left, locals, out problem) && TryValidate(binary.Right, locals, out problem);

            case RangeExpr range:
                return TryValidate(range.Low, locals, out problem) && TryValidate(range.High, locals, out problem);

            case TernaryExpr ternary:
                return TryValidate(ternary.Condition, locals, out problem)
                    && TryValidate(ternary.WhenTrue, locals, out problem)
                    && TryValidate(ternary.WhenFalse, locals, out problem);

            case CoalesceExpr coalesce:
                return TryValidate(coalesce.Left, locals, out problem) && TryValidate(coalesce.Right, locals, out problem);

            case ListExpr list:
                foreach (var element in list.Elements)
                {
                    if (!TryValidate(element, locals, out problem))
                    {
                        return false;
                    }
                }

                return true;

            case MapExpr map:
                foreach (var entry in map.Entries)
                {
                    if (!TryValidate(entry.Key, locals, out problem) || !TryValidate(entry.Value, locals, out problem))
                    {
                        return false;
                    }
                }

                return true;

            case MatchExpr match:
                if (!TryValidate(match.Subject, locals, out problem))
                {
                    return false;
                }

                foreach (var arm in match.Arms)
                {
                    var armLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                    foreach (var binding in arm.Bindings)
                    {
                        armLocals.Add(binding);
                    }

                    if (!TryValidate(arm.Body, armLocals, out problem))
                    {
                        return false;
                    }
                }

                return true;

            default:
                problem = $"expression '{expr.GetType().Name}' is not supported by the runtime evaluator";
                return false;
        }
    }

    private static bool TryValidateCall(CallExpr call, HashSet<string> locals, out string? problem)
    {
        problem = null;
        if (call.Callee is IdentifierExpr fn)
        {
            if (!Functions.IsBuiltIn(fn.Name))
            {
                problem = $"function '{fn.Name}' is not supported by the runtime evaluator";
                return false;
            }

            foreach (var arg in call.Arguments)
            {
                if (!TryValidate(arg, locals, out problem))
                {
                    return false;
                }
            }

            return true;
        }

        if (call.Callee is MemberAccessExpr method)
        {
            if (!TryValidate(method.Target, locals, out problem))
            {
                return false;
            }

            if (MacroNames.Contains(method.Member))
            {
                if (call.Arguments.Count < 2 || call.Arguments[0] is not IdentifierExpr loopVar)
                {
                    problem = $"macro '{method.Member}' needs a loop variable and body";
                    return false;
                }

                var macroLocals = new HashSet<string>(locals, StringComparer.Ordinal) { loopVar.Name };
                for (var i = 1; i < call.Arguments.Count; i++)
                {
                    if (!TryValidate(call.Arguments[i], macroLocals, out problem))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (!Functions.IsBuiltIn(method.Member))
            {
                problem = $"method '{method.Member}' is not supported by the runtime evaluator";
                return false;
            }

            foreach (var arg in call.Arguments)
            {
                if (!TryValidate(arg, locals, out problem))
                {
                    return false;
                }
            }

            return true;
        }

        problem = "unsupported call expression";
        return false;
    }

    private static Dictionary<string, object?> BuildEventMap(EventEnvelope ev)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = ev.Id.Value,
            ["type"] = ev.Type,
            ["sequence"] = ev.Sequence,
            ["executionId"] = ev.ExecutionId.Value,
            ["tenant"] = ev.Tenant.Value,
            ["actor"] = ev.Actor.Id.Value,
            ["subject"] = ev.Subject.Id,
        };

        if (!string.IsNullOrWhiteSpace(ev.PayloadJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.PayloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        map[prop.Name] = ConvertJson(prop.Value);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return map;
    }

    private static object? ConvertJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJson(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(ConvertJson).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var integer) ? integer : (object)element.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => null,
    };
}
