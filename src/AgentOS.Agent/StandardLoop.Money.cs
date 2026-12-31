using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Agent;

public sealed partial class StandardLoop
{
    /// <summary>How often a call that waits for money reads the execution again. A model call takes seconds.</summary>
    private static readonly TimeSpan MoneyPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>A model call that is about to be admitted, as far as its money goes.</summary>
    /// <param name="Offering">Set for a judge: all judges are one principal, so a judge's own earlier calls are those to the same offering.</param>
    /// <param name="Share">The usual reservation, or the one that was given explicitly.</param>
    /// <param name="ApplicationLimit">The application's money limit (ADR-0069), or null when there is none or the reservation was given explicitly.</param>
    /// <param name="AgentLimit">The agent's own limit on the work item (ADR-0067), or null.</param>
    private sealed record CallMoney(
        string WorkItemName, int Turn, PrincipalId Caller, string? Offering, decimal? Share, decimal? ApplicationLimit, decimal? AgentLimit, RunningWork? Running);

    private static CallMoney MoneyFor(WorkStep step, Principal agent, int turn) =>
        new(step.WorkItemName, turn, agent.Id, Offering: null, step.ReserveUsd, step.MoneyLimitUsd, step.AgentLimitUsd, step.Running);

    /// <summary>
    /// The money to reserve, worked out from the journal alone, so a host that takes the run over gets the same amount. A call that does not
    /// fit asks for more than is left. Admission then refuses it and records why. <c>Short</c> says that only the application's money is
    /// missing, which a running call may give back.
    /// </summary>
    private static (decimal? Reserve, bool Short) Ask(CallMoney money, ExecutionState state)
    {
        var usual = money.Share;
        if (money.AgentLimit is { } agentLimit)
        {
            usual = Math.Min(agentLimit, usual ?? agentLimit);
            // Unknown earlier spend is refused by admission, whatever this call reserves.
            if (state.AssignmentSpend(money.WorkItemName, money.Caller, money.Turn) is { } spend)
            {
                var own = agentLimit - spend.Committed;
                if (own < spend.Dearest)
                {
                    return (spend.Dearest, false);
                }

                usual = Math.Min(usual.Value, own);
            }
        }

        if (money.ApplicationLimit is not { } limit || usual is not { } reserve)
        {
            return (usual, false);
        }

        var left = limit - state.MoneyCommitted(money.WorkItemName, money.Turn);
        var dearest = state.DearestModelCall(money.Caller, money.Offering);
        if (left < dearest)
        {
            return (dearest, true);
        }

        // With a limit of 0 USD a call that costs nothing may run.
        return left > 0 || limit == 0 ? (Math.Min(reserve, left), false) : (limit, true);
    }

    /// <summary>
    /// Submits a model call's intent. The reservation belongs to the revision it was worked out from, so it is worked out again after a lost
    /// race. A call that is short of money waits while another call of this run may give some back (ADR-0069).
    /// </summary>
    private async Task<AdmissionResult> BeginWithMoneyAsync(
        CallMoney money, ExecutionState state, Func<ExecutionState, decimal?, CommandEnvelope> command, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (Ask(money, state).Short && money.Running is { } running)
            {
                state = await WaitForMoneyAsync(money, running, state, cancellationToken).ConfigureAwait(false);
            }

            var result = await _pipeline.SubmitAsync(command(state, Ask(money, state).Reserve), cancellationToken).ConfigureAwait(false);
            if (!result.IsRetryableConflict || result.State is null || attempt >= CommandSender.MaxAttempts)
            {
                return result;
            }

            state = result.State;
        }
    }

    /// <summary>Returns the execution once the call fits, or once no running call can give anything back.</summary>
    private async Task<ExecutionState> WaitForMoneyAsync(CallMoney money, RunningWork running, ExecutionState state, CancellationToken cancellationToken)
    {
        using var waiting = running.Waiting(money.WorkItemName);
        while (true)
        {
            // Asked before the execution is read: an item that has ended by now has settled its calls in what is read next.
            var working = running.Now();
            state = await _pipeline.FindExecutionAsync(state.Id, cancellationToken).ConfigureAwait(false) ?? state;
            if (state.Phase != ExecutionPhase.Running || !Ask(money, state).Short || !RunningWork.MayFreeMoney(state, working))
            {
                return state;
            }

            await Task.Delay(MoneyPoll, cancellationToken).ConfigureAwait(false);
        }
    }
}
