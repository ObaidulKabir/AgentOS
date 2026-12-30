using System.Globalization;
using System.Text.RegularExpressions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Runtime.Services;

/// <summary>
/// Compiles each <c>accept Contract(args)</c> into the gate the quality engine runs (ADR-0044). What cannot run is reported, and its
/// criterion is Inconclusive at run time, so an author is never led to think a criterion is checked when it is not.
/// </summary>
public static partial class QualityGates
{
    /// <summary>The quality engine's principal: a system principal, separate from every agent (Runtime §6.3).</summary>
    public const string EnginePrincipal = "aos-quality";

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*(==|!=|<=|>=|<|>)\s*(-?[0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex CriterionForm();

    private static readonly string[] Levels = ["L1", "L2", "by modelFamily", "by provider"];

    public static IReadOnlyDictionary<string, GateDefinition> Build(
        CompiledModule compiled, IReadOnlyList<DeclaredWorkItem> plan, QualitySetup setup, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(setup);
        var contracts = compiled.Nodes.OfType<ContractCsm>().ToDictionary(contract => contract.Name, StringComparer.Ordinal);
        var evaluators = compiled.Nodes.OfType<EvaluatorCsm>().ToDictionary(evaluator => evaluator.Name, StringComparer.Ordinal);
        var application = compiled.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault(app => app.Name == plan.FirstOrDefault()?.ApplicationName);
        var input = ContractReferences.ExecutionInput(application?.Inputs.Where(i => i.DefaultValueSource is null).Select(i => i.Name) ?? []);
        if (application is not null)
            CheckOutcomes(application, compiled.Nodes.OfType<CapabilityCsm>(), contracts, input, warnings);

        var workNames = plan.Select(item => item.WorkItemName).ToHashSet(StringComparer.Ordinal);
        var gates = new Dictionary<string, GateDefinition>(StringComparer.Ordinal);
        foreach (var item in plan.Where(item => item.AcceptContract is not null))
        {
            var owner = $"work item '{item.WorkItemName}'";
            var (name, values) = ContractCall(item.AcceptContract!, owner);
            CheckArguments(values, owner, workNames, input, excludedWork: item.WorkItemName);
            if (!contracts.TryGetValue(name, out var contract))
            {
                warnings.Add($"quality gate '{item.AcceptContract}' of work item '{item.WorkItemName}' names no contract this deployment can run");
                continue;
            }

            var where = $"quality gate '{contract.Name}' of work item '{item.WorkItemName}'";
            CheckCount(contract, values, owner);
            var arguments = contract.Parameters
                .Zip(values, (parameter, value) => ContractReferences.IsExecutionInput(value, input)
                    ? new GateArgument(parameter.Name, null) { ReadsExecutionInput = true }
                    : new GateArgument(parameter.Name, ContractReferences.WorkOutput(value)))
                .ToArray();
            var parameters = contract.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var criteria = contract.Criteria
                .Select(criterion => Criterion(criterion, evaluators, parameters, setup, names, where, warnings))
                .ToArray();

            var revise = contract.Remediation.FirstOrDefault(step => step.Kind == "revise");
            var retry = contract.Remediation.FirstOrDefault(step => step.Kind == "retry");
            foreach (var step in contract.Remediation.Where(step => step.Kind is "escalate model" or "reassign" or "request human review"))
            {
                warnings.Add($"{where}: remediation step '{step.Kind}' is not run yet");
            }

            foreach (var step in contract.Remediation.Where(step => step.Kind == "request waiver"))
            {
                warnings.Add($"{where}: remediation step 'request waiver from {step.Role}' is skipped; waivers are deferred");
            }

            gates[item.WorkItemName] = new GateDefinition(
                contract.Name,
                EnginePrincipal,
                arguments,
                criteria,
                revise is null ? 0 : revise.MaxAttempts ?? 1,
                1 + (retry is null ? 0 : retry.MaxAttempts ?? 1),
                setup.Offerings);
        }

        return gates;
    }

    private static void CheckOutcomes(
        ApplicationVersionCsm application, IEnumerable<CapabilityCsm> capabilities,
        IReadOnlyDictionary<string, ContractCsm> contracts, string? input, List<string> warnings)
    {
        foreach (var objective in application.Objectives)
        {
            if (objective.OutcomeName is null && objective.OutcomeSource is null && objective.OutcomeAcceptContractSource is null) continue;

            var owner = $"outcome '{objective.OutcomeName}' of objective '{objective.Name}'";
            var output = objective.OutcomeSource is { } source ? ContractReferences.WorkOutput(Parse(source, owner)) : null;
            var work = objective.WorkItems.FirstOrDefault(item => item.Name == output);
            if (work is null)
                throw new DeploymentRefusedException($"{owner} must name a work item's output in the same objective");

            if (objective.OutcomeAcceptContractSource is not { } accept) continue;
            var (name, values) = ContractCall(accept, owner);
            if (!contracts.TryGetValue(name, out var contract))
                throw new DeploymentRefusedException($"{owner} names no contract '{name}' this deployment can resolve");

            CheckCount(contract, values, owner);
            CheckArguments(values, owner, objective.WorkItems.Select(item => item.Name).ToHashSet(StringComparer.Ordinal), input);
            var capability = capabilities.FirstOrDefault(c => c.Id == work.CapabilityId || c.Name == work.CapabilityId);
            if (capability is null || !SameType(capability.ReturnType, contract.SubjectType))
                throw new DeploymentRefusedException($"contract '{name}' of {owner} must match the subject type produced by '{work.Name}'");

            warnings.Add($"contract '{name}' of {owner} is not checked yet");
            if (!values.Any(value => ContractReferences.IsExecutionInput(value, input)))
                warnings.Add($"contract '{name}' of {owner} does not take the application's input and cannot compare the result with it");
        }
    }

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

    private static void CheckArguments(IReadOnlyList<Expr> arguments, string owner, IReadOnlySet<string> workNames, string? input, string? excludedWork = null)
    {
        foreach (var value in arguments)
        {
            if (ContractReferences.IsExecutionInput(value, input)) continue;
            if (ContractReferences.WorkOutput(value) is { } work && work != excludedWork && workNames.Contains(work)) continue;
            throw new DeploymentRefusedException($"{owner}: a contract argument must name an available work output in this objective or the application's only input without a default");
        }
    }

    private static GateCriterion Criterion(
        CsmCriterion criterion,
        IReadOnlyDictionary<string, EvaluatorCsm> evaluators,
        IReadOnlySet<string> parameters,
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

        var stray = arguments.FirstOrDefault(argument => argument != "subject" && !parameters.Contains(argument));
        if (stray is not null)
        {
            return Unrunnable($"'{stray}' is neither the subject nor a parameter of the contract");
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
                    + $"of at least {StandardLoop.MinimumAgreement.ToString(CultureInfo.InvariantCulture)}; without one its result is Inconclusive and the gate cannot pass");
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
