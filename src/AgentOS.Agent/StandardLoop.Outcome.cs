using System.Globalization;
using AgentOS.Abstractions;
using AgentOS.Agent.Quality;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Agent;

/// <summary>
/// The quality engine on the execution's outcome (ADR-0063, points 6 and 7). It judges the current version of the outcome after the
/// work has finished. Every mandatory criterion runs, also after one fails, so the verdict names everything that is wrong. It uses the
/// evaluators, the judges and the retries of a gate, and shares no result with the gate of the work item that produced the outcome.
/// </summary>
public sealed partial class StandardLoop
{
    /// <summary>
    /// Judges the current version of the outcome once and records the verdict with every criterion's result; a version already judged
    /// keeps its verdict. Completed is true only when that verdict is Passed. A judge call that failed and may still be retried leaves
    /// the outcome not judged, so a later run continues; its answered calls are in the journal and are not sent again.
    /// </summary>
    public async Task<LocalRunResult> JudgeOutcomeAsync(
        TenantId tenant,
        ExecutionId executionId,
        CorrelationId correlationId,
        OutcomeCheck check,
        AdmissionResult start,
        ExecutionState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(state);
        var contract = check.Contract ?? throw new ArgumentException("The outcome has no contract to judge it by.", nameof(check));
        var artifact = state.OutcomeArtifact ?? throw new ArgumentException("The outcome has not been published.", nameof(state));
        if (state.CurrentOutcomeVerdict is { } decided)
        {
            return Decided(start, state, decided);
        }

        if (state.Phase.IsTerminal())
        {
            return new LocalRunResult(false, start, null, null, $"The execution is {state.Phase}.", state);
        }

        var engine = new Principal(new PrincipalId(contract.Engine), CommandOrigin.System);
        var work = new JudgedWork(
            JudgedWork.Outcome, artifact.WorkItemName, artifact.Version, artifact.Content, artifact.OfferingId, contract,
            state.Steps.FirstOrDefault(step => step.WorkItemName == artifact.WorkItemName)?.Inputs, check.ReserveUsd, check.OutputLimits,
            artifact.Format == ArtifactFormats.Json ? contract.Subject : null,
            check.MaxFailedAttempts);
        var results = new List<OutcomeCriterionResult>();
        foreach (var mandatory in new[] { true, false })
        {
            // Advisory criteria never change the verdict, so they are not paid for on an outcome that is already not accepted.
            if (!mandatory && results.Any(result => result.Outcome != QualityOutcomes.Passed))
            {
                break;
            }

            foreach (var criterion in contract.Criteria.Where(criterion => criterion.Mandatory == mandatory).OrderBy(criterion => criterion.Cost))
            {
                var (judged, result, failed) = await EvaluateAsync(start, tenant, engine, executionId, correlationId, work, state, criterion, cancellationToken).ConfigureAwait(false);
                if (failed is not null)
                {
                    // A judge that will never answer hides no other mandatory result: the verdict cannot be Passed, so the execution does
                    // not complete. An advisory call that may not be made leaves nothing open, so it stops nothing. Any other failure
                    // leaves the call open, and the kernel completes no execution with an open call.
                    var undecided = criterion.Mandatory ? failed.ModelCallGaveUp : failed.Rejection is { IsGovernanceRejection: true };
                    if (!undecided || (failed.State ?? failed.Rejection?.State) is not { Phase: ExecutionPhase.Running } still)
                    {
                        return failed;
                    }

                    (judged, result) = (still, Inconclusive(string.IsNullOrWhiteSpace(failed.Failure) ? "The evaluator's model call failed." : failed.Failure));
                }

                state = judged!;
                results.Add(Recorded(criterion, result!));
            }
        }

        var notPassed = results.Where(result => result.Mandatory && result.Outcome != QualityOutcomes.Passed).ToArray();
        var outcome = notPassed.Length == 0 ? QualityOutcomes.Passed
            : notPassed.Any(result => result.Outcome == QualityOutcomes.Failed) ? QualityOutcomes.Failed
            : QualityOutcomes.Inconclusive;
        var recorded = await SubmitAsync(tenant, engine, executionId, correlationId,
            commandId: CommandIdFor("outcome-" + artifact.Version, executionId, artifact.WorkItemName),
            key: "outcome:" + executionId.Value + ":" + artifact.WorkItemName + ":" + artifact.Version,
            type: CommandTypes.RecordOutcomeVerdict,
            revision: state.Revision,
            payload: new RecordOutcomeVerdictPayload(
                new ArtifactReference(artifact.WorkItemName, artifact.Version, artifact.ContentHash), contract.Contract, outcome,
                notPassed.Select(result => result.Criterion).ToArray(), results),
            cancellationToken).ConfigureAwait(false);
        return recorded is { Accepted: true, State: { CurrentOutcomeVerdict: { } verdict } after }
            ? Decided(start, after, verdict)
            : new LocalRunResult(false, start, null, null, recorded.Message, recorded.State, recorded);
    }

    private static OutcomeCriterionResult Recorded(GateCriterion criterion, CriterionResult result) => new(
        criterion.Name, result.Outcome, criterion.Mandatory, result.Score,
        criterion.Evaluation is null ? null : criterion.Operator,
        criterion.Evaluation is null ? null : criterion.Threshold,
        result.Confidence, RationaleOf(result), EvidenceOf(result));

    /// <summary>
    /// What a verdict means for the run. It names the criteria that did not pass and never a work item to blame: an evaluator says what is
    /// wrong, not what caused it (ADR-0063, point 9). A criterion that could not be decided says why. What a judge wrote is not repeated
    /// here: it stays with the criterion's result.
    /// </summary>
    private static LocalRunResult Decided(AdmissionResult start, ExecutionState state, OutcomeVerdict verdict)
    {
        if (verdict.Outcome == QualityOutcomes.Passed)
        {
            return new LocalRunResult(true, start, null, null, null, state);
        }

        var outcome = $"The outcome '{state.Outcome!.Name}'";
        var failed = verdict.Results.Where(result => result.Mandatory && result.Outcome == QualityOutcomes.Failed).Select(result => result.Criterion).ToArray();
        var undecided = verdict.Results.Where(result => result.Mandatory && result.Outcome == QualityOutcomes.Inconclusive)
            .Select(result => $"{result.Criterion} ({(result.Confidence is { } confidence
                ? $"the judge's confidence was {confidence.ToString(CultureInfo.InvariantCulture)}"
                : result.Rationale?.TrimEnd('.'))})").ToArray();
        var reason = failed.Length > 0
            ? $"{outcome} did not pass its contract {verdict.Contract}. Not passed: {string.Join(", ", failed)}."
                + (undecided.Length > 0 ? $" Not decided: {string.Join(", ", undecided)}." : "")
            : $"{outcome} could not be judged by its contract {verdict.Contract}. Not decided: {string.Join(", ", undecided)}.";
        return new LocalRunResult(false, start, null, null, Shorten(reason), state);
    }
}
