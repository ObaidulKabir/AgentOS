using AgentOS.Abstractions;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services;

/// <summary>
/// How the outcome of an execution stands and what that rests on (ADR-0063, points 4, 8 and 9). It is built only from what the
/// execution recorded, so the API and the command line show the same, and a later deployment does not change it. It says what is
/// wrong. It names no work item to blame and proposes no repair.
/// </summary>
/// <param name="Acceptance">One of <see cref="OutcomeAcceptance"/>, or null while the execution has not ended.</param>
/// <param name="Outcome">Null when the execution recorded no outcome.</param>
/// <param name="NotPassed">The mandatory criteria that did not pass.</param>
/// <param name="Criteria">Every criterion that ran on the outcome's current version. Empty when that version was not judged.</param>
/// <param name="FedBy">Every version that fed the outcome, directly or through other work, nearest first.</param>
/// <param name="Cause"><see cref="UnknownCause"/> for a rejected outcome, because an evaluator says what is wrong and not why. Otherwise null.</param>
public sealed record OutcomeReport(
    string ExecutionId,
    long Revision,
    string Phase,
    string? Acceptance,
    DeclaredOutcome? Outcome,
    IReadOnlyList<string> NotPassed,
    IReadOnlyList<ReportedCriterion> Criteria,
    IReadOnlyList<OutcomeSource> FedBy,
    string? Cause)
{
    public const string UnknownCause = "Unknown";

    public static OutcomeReport Of(ExecutionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var verdict = state.CurrentOutcomeVerdict;
        return new OutcomeReport(
            state.Id.Value,
            state.Revision,
            state.Phase.ToString(),
            AcceptanceOf(state),
            OutcomeOf(state),
            verdict?.NotPassed ?? [],
            (verdict?.Results ?? []).Select(result => Criterion(state, verdict!.Artifact, result)).ToArray(),
            Sources(state),
            verdict?.Outcome == QualityOutcomes.Failed ? UnknownCause : null);
    }

    /// <summary>The acceptance of an ended execution, as its last event names it. While it runs there is none to show.</summary>
    public static string? AcceptanceOf(ExecutionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Phase.IsTerminal() ? state.Acceptance.ToString() : null;
    }

    /// <summary>The outcome recorded when the execution started, with the version that is the outcome now.</summary>
    public static DeclaredOutcome? OutcomeOf(ExecutionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Outcome is { } outcome
            ? new DeclaredOutcome(outcome.Name, outcome.WorkItemName, outcome.Contract,
                state.OutcomeArtifact is { } artifact ? new OutcomeArtifact(artifact.WorkItemName, artifact.Version, artifact.ContentHash) : null)
            : null;
    }

    private static ReportedCriterion Criterion(ExecutionState state, ArtifactReference judged, OutcomeCriterionResult result) => new(
        result.Criterion, result.Outcome, result.Mandatory, result.Score, result.Operator, result.Threshold, result.Confidence,
        state.ModelCallOf($"{judged.WorkItemName}#outcome:{result.Criterion}:{judged.Version}")?.OfferingId,
        result.Rationale, result.Evidence);

    /// <summary>Follows what each step pinned when it began, from the outcome's own step back. A split item's parts feed it too (ADR-0043).</summary>
    private static OutcomeSource[] Sources(ExecutionState state)
    {
        if (state.OutcomeArtifact is not { } outcome)
        {
            return [];
        }

        var found = new List<(ArtifactReference Version, List<string> ReadBy)>();
        var readers = new List<string> { outcome.WorkItemName };
        for (var next = 0; next < readers.Count; next++)
        {
            var reader = readers[next];
            var pinned = state.Steps.Where(step => step.WorkItemName == reader).SelectMany(step => step.Inputs ?? []);
            var parts = state.SplitItemsOf(reader)
                .Select(item => state.LatestArtifact(item.WorkItemName)).OfType<PublishedArtifact>()
                .Select(part => new ArtifactReference(part.WorkItemName, part.Version, part.ContentHash));
            foreach (var version in pinned.Concat(parts).Distinct())
            {
                if (found.FirstOrDefault(source => source.Version == version) is { ReadBy: { } readBy })
                {
                    readBy.Add(reader);
                    continue;
                }

                found.Add((version, [reader]));
                if (!readers.Contains(version.WorkItemName, StringComparer.Ordinal))
                {
                    readers.Add(version.WorkItemName);
                }
            }
        }

        return found.Select(source => new OutcomeSource(source.Version.WorkItemName, source.Version.Version, source.Version.ContentHash, source.ReadBy)).ToArray();
    }
}

/// <summary>The outcome an execution must reach.</summary>
/// <param name="Contract">Null when the outcome has no contract, so nothing judges it.</param>
/// <param name="Artifact">The version that is the outcome, or null while its work item has published nothing.</param>
public sealed record DeclaredOutcome(string Name, string WorkItem, string? Contract, OutcomeArtifact? Artifact);

public sealed record OutcomeArtifact(string WorkItem, int Version, string ContentHash);

/// <summary>One criterion's result. <paramref name="Operator"/> and <paramref name="Threshold"/> are null when it could not run.</summary>
/// <param name="Judge">
/// The offering of the model that was asked, whose own words <paramref name="Rationale"/> may then be: untrusted text. Null when the
/// runtime checked the criterion itself or could not run it.
/// </param>
public sealed record ReportedCriterion(
    string Criterion, string Outcome, bool Mandatory, decimal? Score, string? Operator, decimal? Threshold, decimal? Confidence,
    string? Judge, string? Rationale, IReadOnlyList<string> Evidence);

/// <param name="ReadBy">The work items that read this version on its way to the outcome.</param>
public sealed record OutcomeSource(string WorkItem, int Version, string ContentHash, IReadOnlyList<string> ReadBy);
