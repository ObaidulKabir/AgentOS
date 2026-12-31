using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Language.Results;

/// <summary>No answer can have the type, and why.</summary>
internal sealed class ResultTypeException(string message) : Exception(message);

/// <summary>Resolves a compiled type reference to the shape an answer is checked against.</summary>
internal sealed class ResultTypeBuilder
{
    private readonly Dictionary<string, CsmNode> _declared = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Shape> _shapes = new(StringComparer.Ordinal);
    private readonly List<FieldShape> _defaults = [];
    private readonly HashSet<FieldShape> _defaultsInWork = [];
    private readonly EvalContext _names;

    private ResultTypeBuilder(CompiledModule module)
    {
        var names = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var node in module.Nodes)
        {
            if (node is DataTypeCsm or ArtifactTypeCsm or EnumTypeCsm or UnionTypeCsm)
            {
                _declared.TryAdd(node.Name, node);
            }

            foreach (var member in node is EnumTypeCsm { Members: var members } ? members : [])
            {
                names[member] = member;
            }
        }

        _names = new EvalContext(names);
    }

    public static Slot Build(CompiledModule module, CsmTypeRef type)
    {
        var builder = new ResultTypeBuilder(module);
        var slot = builder.Resolve(type, null);

        // Defaults come last: one can hold a value of a type that was still being resolved when its field was read.
        foreach (var field in builder._defaults)
        {
            field.ResolveDefault?.Invoke();
        }

        return slot;
    }

    private Slot Resolve(CsmTypeRef type, string? fieldName)
    {
        var rules = new List<Rule>();
        var optional = false;
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            optional |= type.IsOptional;
            if (type.RefinementSource is { } source)
            {
                rules.Add(ReadRule(source, fieldName));
            }

            if (Aliased(type) is not { } next)
            {
                break;
            }

            if (!aliases.Add(type.Name))
            {
                throw new ResultTypeException($"the type '{type.Name}' is only another name for itself");
            }

            (type, fieldName) = (next, null);
        }

        rules.Reverse(); // The base type's rules first.
        return new Slot(ShapeOf(type), optional, rules);
    }

    private static bool IsBuiltIn(string name) => BuiltInTypes.Generics.Contains(name) || BuiltInTypes.Scalars.Contains(name);

    private CsmTypeRef? Aliased(CsmTypeRef type) =>
        !IsBuiltIn(type.Name) && _declared.GetValueOrDefault(type.Name) is DataTypeCsm { AliasOf: { } next } ? next : null;

    private Shape ShapeOf(CsmTypeRef type)
    {
        if (type.Name == "Ref")
        {
            throw new ResultTypeException("a result cannot hold a 'Ref': a model cannot know an artifact's version and hash");
        }

        if (BuiltInTypes.Generics.Contains(type.Name))
        {
            var expected = type.Name == "Map" ? 2 : 1;
            if (type.TypeArguments.Count != expected)
            {
                throw new ResultTypeException($"'{type.Name}' takes {expected} type argument(s), found {type.TypeArguments.Count}");
            }

            var first = Resolve(type.TypeArguments[0], null);
            if (type.Name != "Map")
            {
                return new ListShape(first, isSet: type.Name == "Set");
            }

            return !first.IsOptional && ResultChecker.IsWrittenAsText(first.Shape)
                ? new MapShape(first, Resolve(type.TypeArguments[1], null))
                : throw new ResultTypeException($"the keys of a 'Map' in a result must be written as text, and '{type.TypeArguments[0].Name}' is not");
        }

        if (BuiltInTypes.Scalars.Contains(type.Name))
        {
            return new ScalarShape(type.Name);
        }

        if (_shapes.TryGetValue(type.Name, out var known))
        {
            return known;
        }

        switch (_declared.GetValueOrDefault(type.Name))
        {
            case EnumTypeCsm node:
                return _shapes[node.Name] = new EnumShape(node.Members);
            case DataTypeCsm node:
                return Record(node.Name, node.Fields);
            case ArtifactTypeCsm node:
                return Record(node.Name, node.Fields);
            case UnionTypeCsm node:
                var union = new UnionShape(node.Name);
                _shapes[node.Name] = union;
                if (Repeated(node.Cases.Select(c => c.Name)) is { } twice)
                {
                    throw new ResultTypeException($"'{node.Name}' names the case '{twice}' more than once");
                }

                union.Cases = [.. node.Cases.Select(c => new CaseShape(c.Name, Fields($"{node.Name}.{c.Name}", c.Fields, isCase: true)))];
                return union;
            default:
                throw new ResultTypeException($"the module does not declare the type '{type.Name}'");
        }
    }

    private RecordShape Record(string name, IReadOnlyList<CsmField> fields)
    {
        var record = new RecordShape(name);
        _shapes[name] = record; // Before its fields, so that a type can contain itself.
        record.Fields = Fields(name, fields, isCase: false);
        return record;
    }

    private List<FieldShape> Fields(string owner, IReadOnlyList<CsmField> fields, bool isCase)
    {
        if (Repeated(fields.Select(field => field.Name)) is { } twice)
        {
            throw new ResultTypeException($"'{owner}' names the field '{twice}' more than once");
        }

        if (isCase && fields.Any(field => field.Name == UnionShape.CaseField))
        {
            throw new ResultTypeException($"'{owner}' has a field '{UnionShape.CaseField}', the name that says which case a value is");
        }

        var shapes = new List<FieldShape>();
        foreach (var field in fields)
        {
            var shape = new FieldShape(field.Name, field.Type, Resolve(field.Type, field.Name), field.DefaultValueSource);
            if (shape.DefaultSource is { } source)
            {
                shape.ResolveDefault = () => ResolveDefault(owner, shape, source);
                _defaults.Add(shape);
            }

            shapes.Add(shape);
        }

        return shapes;
    }

    private static string? Repeated(IEnumerable<string> names) =>
        names.GroupBy(name => name, StringComparer.Ordinal).FirstOrDefault(group => group.Skip(1).Any())?.Key;

    private Rule ReadRule(string source, string? fieldName)
    {
        try
        {
            return new Rule(source, Units.Common(Parse(source)), fieldName, _names);
        }
        catch (OverflowException)
        {
            throw new ResultTypeException($"the rule '{source}' has an amount that is too large");
        }
    }

    private static Expr Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var expr = Parser.ParseStandaloneExpression(source, diagnostics);
        return diagnostics.HasErrors ? throw new ResultTypeException($"'{source}' does not read as an expression") : expr;
    }

    /// <summary>Works a default out and checks it like an answer, so that a filled-in value fits as well.</summary>
    private void ResolveDefault(string owner, FieldShape field, string source)
    {
        if (!_defaultsInWork.Add(field))
        {
            throw new ResultTypeException($"the default of '{owner}.{field.Name}' contains itself");
        }

        string json;
        try
        {
            json = ToJson(Evaluator.Evaluate(Parse(source), _names));
        }
        catch (Exception ex) when (ResultChecker.IsRuleFailure(ex))
        {
            throw new ResultTypeException($"the default of '{owner}.{field.Name}' cannot be worked out: {ex.Message}");
        }

        var (value, check) = ResultChecker.CheckDefault(field.Slot, json);
        if (check.Problems is [var problem, ..])
        {
            throw new ResultTypeException(
                $"the default of '{owner}.{field.Name}' does not fit its type: {(problem.Path.Length == 0 ? "" : problem.Path + ": ")}expected {problem.Expected}, found {problem.Found}");
        }

        if (check.UndeclaredFields is [var undeclared, ..])
        {
            throw new ResultTypeException($"the default of '{owner}.{field.Name}' has the field '{undeclared}', which its type does not have");
        }

        field.Default = value;
    }

    private static string ToJson(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        long l => JsonText.Number(l),
        decimal d => JsonText.Number(d),
        string s => JsonText.String(s),
        List<object?> list => JsonText.Array(list.Select(ToJson)),
        Dictionary<string, object?> map => JsonText.Object(map.Select(entry => (entry.Key, ToJson(entry.Value)))),
        Quantity { Unit: "%" or "tokens" } q => JsonText.Number(q.Number),
        Quantity q when Units.IsTime(q.Unit) || Units.IsSize(q.Unit) => JsonText.String($"{JsonText.Number(q.Number)} {q.Unit}"),
        Quantity q => JsonText.Object([("amount", JsonText.Number(q.Number)), ("currency", JsonText.String(q.Unit))]),
        _ => throw new ResultTypeException($"a default cannot be {Evaluator.Describe(value)}"),
    };
}
