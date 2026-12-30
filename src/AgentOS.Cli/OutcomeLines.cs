using System.Globalization;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Cli;

/// <summary>
/// How the outcome of an ended execution stands (ADR-0063, points 4, 8 and 9): its acceptance, the version that is the outcome and,
/// when that version was judged, every criterion's result and the versions that fed it. Nothing is printed while the execution runs.
/// </summary>
internal static class OutcomeLines
{
    public static void Write(ExecutionState state, TextWriter output, string prefix = "")
    {
        var report = OutcomeReport.Of(state);
        if (report.Acceptance is null)
        {
            return;
        }

        output.WriteLine($"{prefix}acceptance {report.Acceptance}");
        if (report.Outcome is not { } outcome)
        {
            return;
        }

        output.WriteLine(prefix + Outcome(outcome.Name, outcome.WorkItem, outcome.Artifact?.Version, outcome.Contract));
        if (report.Criteria.Count == 0)
        {
            return;
        }

        foreach (var criterion in report.Criteria)
        {
            Write(criterion, output, prefix);
        }

        foreach (var source in report.FedBy)
        {
            output.WriteLine($"{prefix}fed by {source.WorkItem} version {source.Version}, read by {string.Join(", ", source.ReadBy)}");
        }

        if (report.Cause == OutcomeReport.UnknownCause)
        {
            output.WriteLine($"{prefix}cause not known: the criteria say what is wrong, not which work caused it");
        }
    }

    private static string Outcome(string name, string workItem, int? version, string? contract) =>
        $"outcome {name} is " + (version is { } published ? $"{workItem} version {published}" : $"the output of {workItem}, which published nothing")
        + (contract is null ? "" : $", contract {contract}");

    private static void Write(ReportedCriterion criterion, TextWriter output, string prefix)
    {
        var line = $"{prefix}criterion {criterion.Criterion}{(criterion.Mandatory ? "" : " (advisory)")}: {criterion.Outcome}";
        if (criterion.Score is { } score)
        {
            line += $", score {Number(score)}";
        }

        if (criterion is { Operator: { } rule, Threshold: { } threshold })
        {
            line += $", needs {rule} {Number(threshold)}";
        }

        if (criterion.Confidence is { } confidence)
        {
            line += $", confidence {Number(confidence)}";
        }

        output.WriteLine(line + (criterion.Judge is { } judge ? $", judged by {judge}" : ""));
        if (!string.IsNullOrWhiteSpace(criterion.Rationale))
        {
            output.WriteLine($"{prefix}  {OneLine(criterion.Rationale)}");
        }

        foreach (var evidence in criterion.Evidence)
        {
            output.WriteLine($"{prefix}  - {OneLine(evidence)}");
        }
    }

    /// <summary>A judge or a draft wrote this text, so it may not start a line of its own or send the terminal a command.</summary>
    private static string OneLine(string text) =>
        new([.. string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(character => !char.IsControl(character))]);

    private static string Number(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
