using System.Globalization;
using System.Text.RegularExpressions;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Compiles each <c>accept Contract(args)</c>, on a work item or on the objective's outcome, into what the quality engine runs
/// (ADR-0044, ADR-0063). What cannot run is reported, and its criterion is Inconclusive at run time, so an author is never led to
/// think a criterion is checked when it is not.
/// </summary>
public static partial class QualityGates
{
    /// <summary>The quality engine's principal: a system principal, separate from every agent (Runtime §6.3).</summary>
    public const string EnginePrincipal = "aos-quality";

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*(==|!=|<=|>=|<|>)\s*(-?[0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex CriterionForm();

    private static readonly string[] Levels = ["L1", "L2", "by modelFamily", "by provider"];

    /// <summary>The gate of each gated work item, and the outcome the application's run must reach, if its objective declares one.</summary>
    public static (IReadOnlyDictionary<string, GateDefinition> Gates, OutcomeCheck? Outcome) Build(
        CompiledModule compiled, IReadOnlyList<DeclaredWorkItem> plan, QualitySetup setup, IReadOnlyDictionary<string, DeclaredResult> results, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(results);
        var contracts = compiled.Nodes.OfType<ContractCsm>().ToDictionary(contract => contract.Name, StringComparer.Ordinal);
        var evaluators = compiled.Nodes.OfType<EvaluatorCsm>().ToDictionary(evaluator => evaluator.Name, StringComparer.Ordinal);
        var application = compiled.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault(app => app.Name == plan.FirstOrDefault()?.ApplicationName);
        var input = ContractReferences.ExecutionInput(application?.Inputs.Where(i => i.DefaultValueSource is null).Select(i => i.Name) ?? []);
        var workNames = plan.Select(item => item.WorkItemName).ToHashSet(StringComparer.Ordinal);
        var gates = new Dictionary<string, GateDefinition>(StringComparer.Ordinal);
        foreach (var item in plan.Where(item => item.AcceptContract is not null))
        {
            var owner = $"work item '{item.WorkItemName}'";
            var (name, values) = ContractCall(item.AcceptContract!, owner);
            if (!contracts.TryGetValue(name, out var contract))
            {
                warnings.Add($"quality gate '{item.AcceptContract}' of work item '{item.WorkItemName}' names no contract this deployment can run");
                continue;
            }

            var where = $"quality gate '{contract.Name}' of work item '{item.WorkItemName}'";
            CheckCount(contract, values, owner);
            foreach (var (parameter, _) in contract.Parameters.Zip(values).Where(given => !IsAvailable(given.Second, workNames, input, excludedWork: item.WorkItemName)))
            {
                // The compiler refuses this in new source. A package built before it did still runs as it was built (ADR-0063, point 2).
                warnings.Add($"{where}: parameter '{parameter.Name}' is given neither an earlier result nor the application's only input without a default, "
                    + "so a criterion that reads it is Inconclusive");
            }

            gates[item.WorkItemName] = Contract(contract, values, input, evaluators, setup, results, item.WorkItemName, where, warnings, repairs: true);
        }

        return (gates, application is null ? null : Outcome(application, compiled.Nodes.OfType<CapabilityCsm>().ToArray(), contracts, evaluators, setup, results, input, warnings));
    }

    /// <param name="results">The declared type of each checked work item, whose fields a criterion can name.</param>
    /// <param name="judged">The work item whose result the contract judges.</param>
    /// <param name="repairs">True for a gate, which revises its own draft. A rejected outcome is not repaired yet, so its steps are reported.</param>
    private static GateDefinition Contract(
        ContractCsm contract, IReadOnlyList<Expr> values, string? input, IReadOnlyDictionary<string, EvaluatorCsm> evaluators, QualitySetup setup,
        IReadOnlyDictionary<string, DeclaredResult> results, string judged, string where, List<string> warnings, bool repairs)
    {
        var arguments = contract.Parameters
            .Zip(values, (parameter, value) => ContractReferences.IsExecutionInput(value, input)
                ? new GateArgument(parameter.Name, null) { ReadsExecutionInput = true }
                : new GateArgument(parameter.Name, ContractReferences.WorkOutput(value)) { Type = ContractReferences.WorkOutput(value) is { } work ? results.GetValueOrDefault(work) : null })
            .ToArray();
        // What a criterion can name, each with its declared type when that has fields.
        var parameters = arguments.ToDictionary(argument => argument.Parameter, argument => argument.Type as DeclaredResult, StringComparer.Ordinal);
        parameters["subject"] = results.GetValueOrDefault(judged);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var criteria = contract.Criteria
            .Select(criterion => Criterion(criterion, evaluators, parameters, setup, names, where, warnings))
            .ToArray();

        var revise = contract.Remediation.FirstOrDefault(step => step.Kind == "revise");
        var retry = contract.Remediation.FirstOrDefault(step => step.Kind == "retry");
        foreach (var step in contract.Remediation.Where(step => step.Kind is "escalate model" or "reassign" or "request human review" || (!repairs && step.Kind == "revise")))
        {
            warnings.Add($"{where}: remediation step '{step.Kind}' is not run yet");
        }

        foreach (var step in contract.Remediation.Where(step => step.Kind == "request waiver"))
        {
            warnings.Add($"{where}: remediation step 'request waiver from {step.Role}' is skipped; waivers are deferred");
        }

        return new GateDefinition(
            contract.Name,
            EnginePrincipal,
            arguments,
            criteria,
            !repairs || revise is null ? 0 : revise.MaxAttempts ?? 1,
            1 + (retry is null ? 0 : retry.MaxAttempts ?? 1),
            setup.Offerings) { Subject = results.GetValueOrDefault(judged) };
    }

    /// <summary>
    /// The outcome of the objective that runs, and how its contract is judged. A contract that cannot be bound is refused in every
    /// objective. An outcome without a contract is never refused: a package built before outcomes were checked still runs, and one that
    /// names something other than a work item's output is reported and not recorded.
    /// </summary>
    private static OutcomeCheck? Outcome(
        ApplicationVersionCsm application, IReadOnlyList<CapabilityCsm> capabilities, IReadOnlyDictionary<string, ContractCsm> contracts,
        IReadOnlyDictionary<string, EvaluatorCsm> evaluators, QualitySetup setup, IReadOnlyDictionary<string, DeclaredResult> results, string? input, List<string> warnings)
    {
        var running = application.Objectives.FirstOrDefault(objective => objective.Kind == "Achievement");
        OutcomeCheck? outcome = null;
        foreach (var objective in application.Objectives)
        {
            if (objective.OutcomeName is not { } outcomeName || objective.OutcomeSource is not { } source) continue;

            var owner = $"outcome '{outcomeName}' of objective '{objective.Name}'";
            var diagnostics = new DiagnosticBag();
            var expression = Parser.ParseStandaloneExpression(source, diagnostics);
            var output = diagnostics.HasErrors ? null : ContractReferences.WorkOutput(expression);
            var work = objective.WorkItems.FirstOrDefault(item => item.Name == output);
            if (objective.OutcomeAcceptContractSource is not { } accept)
            {
                if (objective != running) continue;
                if (work is null)
                    warnings.Add($"{owner} is not recorded: '{source}' is not the output of a work item in the same objective");
                else
                    outcome = new OutcomeCheck(new OutcomeDeclaration(outcomeName, work.Name));
                continue;
            }

            if (work is null)
                throw new DeploymentRefusedException($"{owner} must name a work item's output in the same objective");

            var (name, values) = ContractCall(accept, owner);
            if (!contracts.TryGetValue(name, out var contract))
                throw new DeploymentRefusedException($"{owner} names no contract '{name}' this deployment can resolve");

            CheckCount(contract, values, owner);
            var workNames = objective.WorkItems.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
            if (!values.All(value => IsAvailable(value, workNames, input)))
                throw new DeploymentRefusedException($"{owner}: a contract argument must name an available work output in this objective or the application's only input without a default");

            var capability = capabilities.FirstOrDefault(c => c.Id == work.CapabilityId || c.Name == work.CapabilityId);
            if (capability is null || !SameType(capability.ReturnType, contract.SubjectType))
                throw new DeploymentRefusedException($"contract '{name}' of {owner} must match the subject type produced by '{work.Name}'");

            if (objective != running) continue;
            var where = $"contract '{name}' of {owner}";
            var check = Contract(contract, values, input, evaluators, setup, results, work.Name, where, warnings, repairs: false);
            if (check.Criteria.Any(criterion => criterion.Mandatory && !CanDecide(criterion)))
                warnings.Add($"{where}: a mandatory criterion cannot be decided, so no execution can complete until it can");
            if (!check.Criteria.Any(criterion => criterion.Mandatory))
                warnings.Add($"{where} has no 'require' criterion, so it accepts every result");
            if (!values.Any(value => ContractReferences.IsExecutionInput(value, input)))
                warnings.Add($"{where} does not take the application's input and cannot compare the result with it");
            var revise = contract.Remediation.FirstOrDefault(step => step.Kind == "revise");
            var maxRepairs = revise is null ? 0 : Math.Max(0, revise.MaxAttempts ?? 1);
            outcome = new OutcomeCheck(new OutcomeDeclaration(outcomeName, work.Name, contract.Name, maxRepairs), check);
        }

        return outcome;
    }

    private static bool CanDecide(GateCriterion criterion) =>
        criterion.Evaluation is not null
        && (criterion.Evaluation is not ModelEvaluation model || (model.AgreementLowerBound ?? 0m) >= StandardLoop.MinimumAgreement);

    private static bool SameType(CsmTypeRef left, CsmTypeRef right) =>
        left.Name == right.Name && left.IsOptional == right.IsOptional && left.TypeArguments.Count == right.TypeArguments.Count
        && left.TypeArguments.Zip(right.TypeArguments, SameType).All(matches => matches);

    private static Expr Parse(string source, string owner)
    {
        var diagnostics = new DiagnosticBag();
        var expression = Parser.ParseStandaloneExpression(source, diagnostics);
        return diagnostics.HasErrors
            ? throw new DeploymentRefusedException($"{owner} has an invalid expression '{source}'")
            : expression;
    }

    private static (string Name, IReadOnlyList<Expr> Arguments) ContractCall(string source, string owner) =>
        Parse(source, owner) is CallExpr { Callee: IdentifierExpr name } call
            ? (name.Name, call.Arguments)
            : throw new DeploymentRefusedException($"{owner}: 'accept' needs a contract call");

    private static void CheckCount(ContractCsm contract, IReadOnlyList<Expr> arguments, string owner)
    {
        if (contract.Parameters.Count != arguments.Count)
            throw new DeploymentRefusedException($"{owner}: contract '{contract.Name}' takes {contract.Parameters.Count} argument(s), found {arguments.Count}");
    }

    /// <summary>Whether the runtime can give a contract this argument: the application's input, or the output of a work item other than the judged one.</summary>
    private static bool IsAvailable(Expr value, IReadOnlySet<string> workNames, string? input, string? excludedWork = null) =>
        ContractReferences.IsExecutionInput(value, input)
        || (ContractReferences.WorkOutput(value) is { } work && work != excludedWork && workNames.Contains(work));

    private static GateCriterion Criterion(
        CsmCriterion criterion,
        IReadOnlyDictionary<string, EvaluatorCsm> evaluators,
        IReadOnlyDictionary<string, DeclaredResult?> parameters,
        QualitySetup setup,
        HashSet<string> names,
        string where,
        List<string> warnings)
    {
        var form = CriterionForm().Match(criterion.CheckSource);
        if (!form.Success)
        {
            var name = Unique(names, "criterion");
            warnings.Add($"{where}: criterion '{criterion.CheckSource}' is not run: a criterion compares one evaluator's score with a number");
            return new GateCriterion(name, criterion.IsMandatory, criterion.CheckSource, "", [], "", 0m, null,
                "This criterion's form is not supported yet: a criterion compares one evaluator's score with a number.");
        }

        var evaluatorName = form.Groups[1].Value;
        var key = Unique(names, evaluatorName);
        var arguments = Split(form.Groups[2].Value);
        var threshold = decimal.Parse(form.Groups[4].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        GateCriterion Unrunnable(string reason)
        {
            warnings.Add($"{where}: criterion '{criterion.CheckSource}' is not run: {reason}");
            return new GateCriterion(key, criterion.IsMandatory, criterion.CheckSource, evaluatorName, arguments, form.Groups[3].Value, threshold, null,
                char.ToUpperInvariant(reason[0]) + reason[1..] + ".");
        }

        foreach (var argument in arguments)
        {
            var path = argument.Split('.');
            if (!parameters.TryGetValue(path[0], out var type))
            {
                return Unrunnable($"'{argument}' is neither the subject nor a parameter of the contract");
            }

            if (path.Length > 1 && type?.HasField(path[1..]) != true)
            {
                return Unrunnable($"'{argument}' names no field that can be read");
            }
        }

        if (!evaluators.TryGetValue(evaluatorName, out var evaluator))
        {
            return Unrunnable($"no evaluator named '{evaluatorName}' is declared");
        }

        GateEvaluation evaluation;
        if (evaluator.EvaluatorKind == "Model")
        {
            var independence = criterion.Independence ?? "L2";
            if (!Levels.Contains(independence))
            {
                return Unrunnable($"independence '{independence}' is not supported yet");
            }

            var rubric = Rubric(evaluator.RubricSource);
            setup.Calibration.TryGetValue(evaluatorName, out var record);
            if (record is not null && record.CriterionSha256 != CalibrationRecord.Fingerprint(rubric, form.Groups[3].Value, threshold, arguments))
            {
                warnings.Add($"{where}: calibration of '{evaluatorName}' is for a different rubric or decision rule");
                record = null;
            }

            var calibrated = record?.AgreementLowerBound;
            if (criterion.IsMandatory && (calibrated ?? 0m) < StandardLoop.MinimumAgreement)
            {
                warnings.Add($"{where}: mandatory criterion '{criterion.CheckSource}' needs a calibration record for '{evaluatorName}' with agreement "
                    + $"of at least {StandardLoop.MinimumAgreement.ToString(CultureInfo.InvariantCulture)}; without one its result is Inconclusive and the contract cannot pass");
            }

            evaluation = new ModelEvaluation(rubric, ModelNeeds.Needs(evaluator.ModelRequirements), independence, calibrated, record?.JudgeOffering);
        }
        else
        {
            if (!setup.Evaluators.TryGetValue(evaluatorName, out var binding))
            {
                return Unrunnable($"evaluator '{evaluatorName}' is not bound to a built-in in this deployment");
            }

            if (!BuiltInEvaluators.All.TryGetValue(binding.BuiltIn, out var builtIn))
            {
                return Unrunnable($"no built-in evaluator is named '{binding.BuiltIn}'");
            }

            if (builtIn.CheckSettings(binding.Settings) is { } wrong)
            {
                return Unrunnable(wrong);
            }

            evaluation = new BuiltInEvaluation(builtIn, binding.Settings);
        }

        return new GateCriterion(key, criterion.IsMandatory, criterion.CheckSource, evaluatorName, arguments, form.Groups[3].Value, threshold, evaluation);
    }

    /// <summary>The rubric's text without its quotes; a triple-quoted rubric loses its indentation.</summary>
    private static string Rubric(string? source)
    {
        var text = source?.Trim() ?? "";
        if (text.StartsWith("\"\"\"", StringComparison.Ordinal) && text.EndsWith("\"\"\"", StringComparison.Ordinal) && text.Length >= 6)
        {
            return string.Join("\n", text[3..^3].Split('\n').Select(line => line.Trim())).Trim();
        }

        return text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : text;
    }

    private static IReadOnlyList<string> Split(string arguments) =>
        arguments.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Unique(HashSet<string> names, string name)
    {
        var candidate = name;
        for (var n = 2; !names.Add(candidate); n++)
        {
            candidate = name + "#" + n;
        }

        return candidate;
    }
}
