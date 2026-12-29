using System.Globalization;
using System.Text.RegularExpressions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Language.Csm;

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

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*$")]
    private static partial Regex CallForm();

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\.output\s*$")]
    private static partial Regex OutputOf();

    private static readonly string[] Levels = ["L1", "L2", "by modelFamily", "by provider"];

    public static IReadOnlyDictionary<string, GateDefinition> Build(
        CompiledModule compiled, IReadOnlyList<DeclaredWorkItem> plan, QualitySetup setup, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(setup);
        var contracts = compiled.Nodes.OfType<ContractCsm>().ToDictionary(contract => contract.Name, StringComparer.Ordinal);
        var evaluators = compiled.Nodes.OfType<EvaluatorCsm>().ToDictionary(evaluator => evaluator.Name, StringComparer.Ordinal);
        var gates = new Dictionary<string, GateDefinition>(StringComparer.Ordinal);
        foreach (var item in plan.Where(item => item.AcceptContract is not null))
        {
            var call = CallForm().Match(item.AcceptContract!);
            if (!call.Success || !contracts.TryGetValue(call.Groups[1].Value, out var contract))
            {
                warnings.Add($"quality gate '{item.AcceptContract}' of work item '{item.WorkItemName}' names no contract this deployment can run");
                continue;
            }

            var where = $"quality gate '{contract.Name}' of work item '{item.WorkItemName}'";
            var values = Split(call.Groups[2].Value);
            var arguments = contract.Parameters
                .Select((parameter, index) => new GateArgument(
                    parameter.Name,
                    index < values.Count && OutputOf().Match(values[index]) is { Success: true } output ? output.Groups[1].Value : parameter.Name))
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
