using AgentOS.Language.Ast;
using AgentOS.Language.Evaluation;

namespace AgentOS.Language.Results;

/// <summary>
/// Finds what no value could ever meet in a <c>where</c> rule: a name the rule cannot see, a function that does not exist, a field a
/// record does not have, or a comparison of two kinds that cannot be compared (ADR-0065, point 7). Without this, the author would first
/// hear of it when every answer is refused.
/// </summary>
internal sealed class RuleNames
{
    private static readonly HashSet<string> Macros = ["all", "exists", "exists_one", "filter", "map"];

    /// <summary>A number of each size and sign, so that an 'or' or a division does not hide or cause a problem by chance.</summary>
    private static readonly decimal[] Samples = [1, 0, 1_000_000, -1];

    private readonly IReadOnlySet<string> _members;
    private readonly List<string> _problems = [];

    private RuleNames(IReadOnlySet<string> members) => _members = members;

    /// <param name="slot">What the rule is about, or null when that is not known.</param>
    /// <param name="fieldName">The field the rule belongs to, whose name the rule may use for its value.</param>
    /// <param name="siblings">The other fields of the same record, which a rule cannot see.</param>
    /// <param name="members">The members of the module's enums.</param>
    public static IReadOnlyList<string> Problems(
        Expr rule, Slot? slot, string? fieldName, IReadOnlySet<string> siblings, IReadOnlySet<string> members)
    {
        var names = new RuleNames(members);
        var scope = new Dictionary<string, Slot?>(StringComparer.Ordinal) { ["value"] = slot };
        if (fieldName is not null)
        {
            scope[fieldName] = slot;
        }

        names.Visit(rule, scope, fieldName, siblings);
        if (names._problems.Count == 0 && slot?.Shape is ScalarShape scalar)
        {
            names.TryOut(rule, scalar, fieldName);
        }

        return names._problems;
    }

    /// <summary>Checks one expression and returns what it gives, or null when that is not known.</summary>
    private Slot? Visit(Expr expr, IReadOnlyDictionary<string, Slot?> scope, string? fieldName, IReadOnlySet<string> siblings)
    {
        Slot? Inner(Expr inner) => Visit(inner, scope, fieldName, siblings);
        switch (expr)
        {
            case IdentifierExpr name:
                if (scope.TryGetValue(name.Name, out var known))
                {
                    return known;
                }

                if (!_members.Contains(name.Name))
                {
                    _problems.Add(siblings.Contains(name.Name)
                        ? $"it names '{name.Name}', another field. A rule sees only its own value; a contract compares fields with each other"
                        : $"it names '{name.Name}', which is not known here. A rule can name {(fieldName is null ? "'value'" : $"'{fieldName}', 'value'")} and the members of enums");
                }

                return null;

            case CallExpr { Callee: MemberAccessExpr { Target: var target } method } call when Macros.Contains(method.Member):
                var over = Inner(target);
                if (call.Arguments is not [IdentifierExpr item, var body])
                {
                    _problems.Add($"'{method.Member}' needs a name for the item and a condition, such as lines.{method.Member}(line, line.amount > 0)");
                    return null;
                }

                var inside = new Dictionary<string, Slot?>(scope, StringComparer.Ordinal)
                {
                    [item.Name] = over?.Shape switch { ListShape list => list.Item, MapShape map => map.Key, _ => null },
                };
                Visit(body, inside, fieldName, siblings);
                return method.Member == "filter" ? over : null;

            case CallExpr call:
                var function = call.Callee switch { IdentifierExpr plain => plain.Name, MemberAccessExpr method => method.Member, _ => null };
                if (function is null || !Functions.IsBuiltIn(function))
                {
                    _problems.Add($"it calls '{function ?? "an expression"}', which is not a function a rule can use");
                }

                if (call.Callee is MemberAccessExpr on)
                {
                    Inner(on.Target);
                }

                foreach (var argument in call.Arguments)
                {
                    Inner(argument);
                }

                return null;

            case MemberAccessExpr member:
                var owner = Inner(member.Target);
                switch (owner?.Shape)
                {
                    case RecordShape record when record.Fields.FirstOrDefault(field => field.Name == member.Member) is { } found:
                        return found.Slot;
                    case RecordShape record:
                        _problems.Add($"'{record.Name}' has no field '{member.Member}'");
                        return null;
                    case ScalarShape { Name: "Money" }:
                        _problems.Add($"'{member.Member}' cannot be read from Money. Compare the whole amount, such as value > 0 EUR");
                        return null;
                    case ScalarShape or EnumShape or ListShape:
                        _problems.Add($"'{member.Member}' cannot be read from {ResultChecker.Expected(owner.Shape)}");
                        return null;
                    default:
                        return null;
                }

            case IndexExpr index:
                var indexed = Inner(index.Target);
                Inner(index.Index);
                return indexed?.Shape switch { ListShape list => list.Item, MapShape map => map.Value, _ => null };

            case MatchExpr match:
                Inner(match.Subject);
                foreach (var arm in match.Arms)
                {
                    var bound = new Dictionary<string, Slot?>(scope, StringComparer.Ordinal);
                    foreach (var binding in arm.Bindings)
                    {
                        bound[binding] = null;
                    }

                    Visit(arm.Body, bound, fieldName, siblings);
                }

                return null;

            default:
                foreach (var child in ExprWalker.Children(expr))
                {
                    Inner(child);
                }

                return null;
        }
    }

    /// <summary>
    /// Works a rule about a number or a quantity out for a few values. When it fails for all of them, it compares kinds that cannot be
    /// compared, such as <c>Tokens</c> with a number without a unit.
    /// </summary>
    private void TryOut(Expr rule, ScalarShape shape, string? fieldName)
    {
        Expr common;
        try
        {
            common = Units.Common(rule);
        }
        catch (OverflowException)
        {
            _problems.Add("it has an amount that is too large");
            return;
        }

        var currencies = ExprWalker.All(rule).OfType<QuantityLiteralExpr>().Select(quantity => quantity.Unit)
            .Where(unit => unit.Length == 3 && unit.All(char.IsAsciiLetterUpper)).Distinct(StringComparer.Ordinal).DefaultIfEmpty("EUR").ToArray();
        var values = shape.Name switch
        {
            "Int" => Samples.Select(sample => (object)(long)sample),
            "Decimal" or "Score" => Samples.Select(sample => (object)sample),
            "Percentage" => Samples.Select(sample => (object)new Quantity(sample, "%")),
            "Tokens" => Samples.Select(sample => (object)new Quantity(sample, "tokens")),
            "Duration" => Samples.Select(sample => (object)new Quantity(sample, "ms")),
            "Bytes" => Samples.Select(sample => (object)new Quantity(sample, "B")),
            "Money" => currencies.SelectMany(currency => Samples.Select(sample => (object)new Quantity(sample, currency))),
            _ => [],
        };
        string? why = null;
        foreach (var value in values)
        {
            var names = _members.ToDictionary(member => member, member => (object?)member, StringComparer.Ordinal);
            names["value"] = value;
            if (fieldName is not null)
            {
                names[fieldName] = value;
            }

            try
            {
                if (Evaluator.Evaluate(common, new EvalContext(names)) is bool)
                {
                    return;
                }

                why ??= "it does not give true or false";
            }
            catch (Exception ex) when (ResultChecker.IsRuleFailure(ex))
            {
                why ??= $"it cannot be worked out for a value of type {shape.Name}: {ex.Message}";
            }
        }

        if (why is not null)
        {
            _problems.Add(why);
        }
    }
}
