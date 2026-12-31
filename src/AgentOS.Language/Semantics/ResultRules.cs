using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Results;

namespace AgentOS.Language.Semantics;

/// <summary>
/// The compiler's side of typed results (ADR-0065, point 7): an answer is checked against its declared type, and a later step or a
/// criterion can read one field of it. So a type that no answer can have, and a field that cannot be read, are errors before a run.
/// </summary>
internal sealed class ResultRules
{
    private readonly ModuleFile _module;
    private readonly Binder _binder;
    private readonly DiagnosticBag _diagnostics;
    private readonly CompiledModule _compiled;
    private readonly HashSet<string> _enumMembers;
    private readonly Dictionary<string, (ResultType? Type, string? Reason)> _types = new(StringComparer.Ordinal);

    private ResultRules(ModuleFile module, Binder binder, DiagnosticBag diagnostics)
    {
        _module = module;
        _binder = binder;
        _diagnostics = diagnostics;
        _compiled = Lowering.Lower(module, binder);
        _enumMembers = module.Declarations.OfType<EnumDecl>().SelectMany(e => e.Members).ToHashSet(StringComparer.Ordinal);
    }

    public static void Check(ModuleFile module, Binder binder, DiagnosticBag diagnostics)
    {
        // A name that does not resolve, or is declared twice, is reported already, and would only be reported again here in other words.
        if (diagnostics.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && (d.Code is "AOL3001" or "AOL3002" || d.Code.StartsWith("AOL1", StringComparison.Ordinal))))
        {
            return;
        }

        var rules = new ResultRules(module, binder, diagnostics);
        var before = diagnostics.Diagnostics.Count;
        rules.CheckTypes();
        if (diagnostics.Diagnostics.Count == before)
        {
            rules.CheckResults();
        }

        rules.CheckContracts();
        rules.CheckArguments();
    }

    // ----- types -----

    private void CheckTypes()
    {
        foreach (var declaration in _module.Declarations)
        {
            switch (declaration)
            {
                case TypeDecl type:
                    if (type.AliasOf is { } alias) CheckRules($"type '{type.Name}'", alias, null, []);
                    CheckFields(type.Name, type.Fields);
                    break;
                case ArtifactDecl artifact:
                    CheckFields(artifact.Name, artifact.Fields);
                    break;
                case UnionDecl union:
                    foreach (var @case in union.Cases) CheckFields($"{union.Name}.{@case.Name}", @case.Fields);
                    break;
                case CapabilityDecl capability:
                    CheckRules($"the result of '{capability.Name}'", capability.ReturnType, null, []);
                    break;
            }
        }
    }

    private void CheckFields(string owner, IReadOnlyList<FieldDecl> fields)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!seen.Add(field.Name))
                _diagnostics.ReportError("AOL3052", $"'{owner}' names the field '{field.Name}' more than once", field.Span);
            CheckRules($"field '{owner}.{field.Name}'", field.Type, field.Name, names);
        }
    }

    private void CheckRules(string owner, TypeRef type, string? fieldName, HashSet<string> siblings)
    {
        if (type.Refinement is { } rule)
        {
            foreach (var problem in RuleNames.Problems(rule, SlotOf(type), fieldName, siblings, _enumMembers).Distinct())
                _diagnostics.ReportError("AOL3053", $"The rule of {owner} can never be met: {problem}", rule.Span);
        }

        foreach (var argument in type.TypeArguments) CheckRules(owner, argument, null, siblings);
    }

    private Slot? SlotOf(TypeRef type)
    {
        try
        {
            return ResultTypeBuilder.Build(_compiled, Lowering.LowerTypeRef(type));
        }
        catch (ResultTypeException)
        {
            return null; // Reported where the type is used as a result.
        }
    }

    // ----- results -----

    /// <summary>Only the capabilities that a work item calls: a tool's answer is not checked.</summary>
    private void CheckResults()
    {
        var called = _module.Declarations.OfType<ApplicationDecl>().SelectMany(app => app.Objectives)
            .SelectMany(objective => objective.WorkItems).Select(work => work.CapabilityName).ToHashSet(StringComparer.Ordinal);
        foreach (var capability in _module.Declarations.OfType<CapabilityDecl>().Where(capability => called.Contains(capability.Name)))
        {
            if (Resolve(capability.ReturnType) is { Reason: { } reason })
                _diagnostics.ReportError("AOL3052", $"No answer can be checked against the result type of '{capability.Name}': {reason}", capability.ReturnType.Span);
        }
    }

    private (ResultType? Type, string? Reason) Resolve(TypeRef type)
    {
        var name = Formatting.ModulePrinter.PrintTypeRef(type);
        if (!_types.TryGetValue(name, out var resolved))
        {
            resolved = ResultType.TryCreate(_compiled, Lowering.LowerTypeRef(type), out var result, out var reason) ? (result, null) : (null, reason);
            _types[name] = resolved;
        }

        return resolved;
    }

    // ----- one field of a result -----

    private void CheckArguments()
    {
        foreach (var objective in _module.Declarations.OfType<ApplicationDecl>().SelectMany(app => app.Objectives))
        {
            var results = new Dictionary<string, TypeRef>(StringComparer.Ordinal);
            foreach (var work in objective.WorkItems)
                if (_binder.FindCapability(work.CapabilityName) is { } capability) results.TryAdd(work.Name, capability.ReturnType);

            foreach (var work in objective.WorkItems)
            {
                var parameters = _binder.FindCapability(work.CapabilityName)?.Parameters ?? [];
                foreach (var (argument, index) in work.Arguments.Select((argument, index) => (argument, index)))
                {
                    if (ContractReferences.WorkField(argument) is { } named && results.TryGetValue(named.Work, out var result))
                    {
                        CheckField($"Work item '{work.Name}'", argument, result, named.Path, index < parameters.Count ? parameters[index] : null);
                        continue;
                    }

                    if (ReadsInto(argument, target => ContractReferences.WorkOutput(target) is { } output && results.ContainsKey(output)))
                        ReportExpression($"Work item '{work.Name}'", argument, "read.output.total");
                }
            }
        }
    }

    private void CheckContracts()
    {
        foreach (var contract in _module.Declarations.OfType<ContractDecl>())
        {
            var types = new Dictionary<string, TypeRef>(StringComparer.Ordinal) { ["subject"] = contract.SubjectType };
            foreach (var parameter in contract.Parameters) types.TryAdd(parameter.Name, parameter.Type);

            foreach (var criterion in contract.Criteria)
            {
                foreach (var (name, call) in ExprWalker.CollectPlainCalls(criterion.Check))
                {
                    if (_binder.FindEvaluator(name) is not { } evaluator) continue;

                    foreach (var (argument, index) in call.Arguments.Select((argument, index) => (argument, index)))
                    {
                        if (ContractReferences.FieldPath(argument) is { } named && types.TryGetValue(named.Root, out var type))
                        {
                            CheckField($"Contract '{contract.Name}'", argument, type, named.Path, index < evaluator.Parameters.Count ? evaluator.Parameters[index] : null);
                            continue;
                        }

                        if (ReadsInto(argument, target => target is IdentifierExpr root && types.ContainsKey(root.Name)))
                            ReportExpression($"Contract '{contract.Name}'", argument, "subject.total");
                    }
                }
            }
        }
    }

    /// <param name="path">Empty for the whole result, which was always possible and is not looked at here.</param>
    private void CheckField(string owner, Expr argument, TypeRef result, IReadOnlyList<string> path, ParameterDecl? parameter)
    {
        if (path.Count == 0 || Resolve(result).Type is not { } type) return;

        var source = Formatting.ExprPrinter.Print(argument);
        if (type.IsPlainText)
        {
            _diagnostics.ReportError("AOL3049", $"{owner} reads '{source}', but the result is 'Text', which has no fields", argument.Span);
            return;
        }

        if (!type.TryField(path, out var field, out var reason))
        {
            _diagnostics.ReportError("AOL3049", $"{owner} reads '{source}', but {reason}", argument.Span);
            return;
        }

        if (parameter is null) return;

        var wanted = Lowering.LowerTypeRef(parameter.Type);
        if (!IsGiven(field.Type, wanted, out var maybeAbsent))
        {
            _diagnostics.ReportError("AOL3050",
                $"{owner} gives '{source}', which is '{ResultType.NameOf(field.Type)}', to the parameter '{parameter.Name}', which is '{ResultType.NameOf(wanted)}'",
                argument.Span);
        }
        else if (field.IsOptional && !maybeAbsent)
        {
            _diagnostics.ReportError("AOL3050",
                $"{owner} gives '{source}', which may be absent, to the parameter '{parameter.Name}', which needs a value. Write its type as '{ResultType.NameOf(wanted)}?', or make the field required",
                argument.Span);
        }
    }

    /// <summary>
    /// Whether a value of type <paramref name="from"/> can be given where <paramref name="to"/> is asked for. An alias is the same type.
    /// A refined type can stand for the type it refines, and not the other way round (AOL §5.1, §5.3).
    /// </summary>
    private bool IsGiven(CsmTypeRef from, CsmTypeRef to, out bool maybeAbsent)
    {
        maybeAbsent = to.IsOptional;
        for (var hops = 0; to.RefinementSource is null && Aliased(to) is { RefinementSource: null } next && hops <= _module.Declarations.Count; hops++)
        {
            to = next;
            maybeAbsent |= to.IsOptional;
        }

        for (var hops = 0; hops <= _module.Declarations.Count; hops++)
        {
            if (Same(from, to)) return true;
            if (Aliased(from) is not { } next) return false;
            from = next;
        }

        return false;
    }

    private bool Same(CsmTypeRef from, CsmTypeRef to) =>
        from.Name == to.Name && from.TypeArguments.Count == to.TypeArguments.Count
        && from.TypeArguments.Zip(to.TypeArguments, (mine, theirs) => IsGiven(mine, theirs, out var absent) && (absent || !mine.IsOptional)).All(fits => fits);

    private CsmTypeRef? Aliased(CsmTypeRef type) =>
        _binder.Declarations.GetValueOrDefault(type.Name) is TypeDecl { AliasOf: { } next } ? Lowering.LowerTypeRef(next) : null;

    /// <summary>Whether an expression looks inside a value: a member or an item of what <paramref name="isValue"/> accepts.</summary>
    private static bool ReadsInto(Expr expression, Func<Expr, bool> isValue) => ExprWalker.All(expression).Any(inner => inner switch
    {
        MemberAccessExpr member => isValue(member.Target),
        IndexExpr index => isValue(index.Target),
        _ => false,
    });

    private void ReportExpression(string owner, Expr argument, string example) =>
        _diagnostics.ReportError("AOL3051",
            $"{owner} is given '{Formatting.ExprPrinter.Print(argument)}'. An argument names a whole result or one field of it, such as {example}, and works nothing out",
            argument.Span);
}
