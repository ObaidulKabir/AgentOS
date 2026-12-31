using System.Globalization;
using AgentOS.Abstractions;
using AgentOS.Agent.Quality;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Cli;

/// <summary>
/// What a run that failed, or that waits for a person, got done: its events, the work that finished, the work that did not, and the reported cost. A
/// local run without PostgreSQL is gone when the process ends, so paid work that is not printed here is lost.
/// </summary>
internal static class RunProgress
{
    public static void Write(ExecutionState state, IReadOnlyList<EventEnvelope> events, IReadOnlyDictionary<string, DeclaredResult> results, TextWriter output, bool waits = false)
    {
        output.WriteLine($"aos: progress of execution {state.Id.Value} {(waits ? "so far" : "before it failed")}:");
        foreach (var happened in events)
        {
            output.WriteLine($"event {happened.Sequence} {happened.Type}");
        }

        CallTimes.Write(events, output);

        foreach (var name in state.Steps.Select(step => step.WorkItemName).Distinct(StringComparer.Ordinal))
        {
            WriteWork(state, name, results, output);
        }

        WriteCost(state, output);
        OutcomeLines.Write(state, output, "aos: ");
    }

    private static void WriteWork(ExecutionState state, string name, IReadOnlyDictionary<string, DeclaredResult> results, TextWriter output)
    {
        if (state.LatestArtifact(name) is { } artifact)
        {
            output.WriteLine($"aos: work '{name}' finished:");
            output.WriteLine(Cli.ReadableText(artifact, results));
            return;
        }

        output.WriteLine($"aos: work '{name}' did not finish");
        if (state.ModelCallOf(name) is { FailedAttempts: > 0, Content: null } call)
        {
            output.WriteLine($"aos: its last model call failed {Count(call.FailedAttempts, "time")}: {call.LastFailure}");
        }

        var draft = state.ModelCalls
            .Where(answered => answered.WorkItemName == name && !string.IsNullOrWhiteSpace(answered.Content))
            .MaxBy(answered => answered.Turn);
        if (draft is null)
        {
            return;
        }

        foreach (var verdict in state.VerdictsOf(name, draft.Turn))
        {
            output.WriteLine($"aos: quality check '{verdict.Criterion}': {verdict.Outcome}"
                + (string.IsNullOrWhiteSpace(verdict.Rationale) ? "" : $" ({verdict.Rationale})"));
            if (verdict.Criterion != DeclaredAnswer.Criterion)
            {
                continue;
            }

            foreach (var problem in verdict.Evidence)
            {
                output.WriteLine($"aos:   {problem}");
            }
        }

        output.WriteLine($"aos: last draft of '{name}', not published:");
        output.WriteLine(draft.Content);
    }

    /// <summary>Only costs the provider's answers reported. A refused or cut-off call records none, even if it was charged.</summary>
    private static void WriteCost(ExecutionState state, TextWriter output)
    {
        var answered = state.ModelCalls.Where(call => call.Content is not null).ToArray();
        var priced = answered.Where(call => call.ActualUsd is not null).ToArray();
        var cost = priced.Sum(call => call.ActualUsd!.Value).ToString("0.######", CultureInfo.InvariantCulture);
        var line = $"aos: cost so far: {cost} USD for {Count(priced.Length, "answered model call")}";
        if (answered.Length > priced.Length)
        {
            line += $"; {answered.Length - priced.Length} more reported no cost";
        }

        if (state.ModelCalls.Sum(call => call.FailedAttempts) is > 0 and var failed)
        {
            line += $"; {Count(failed, "failed attempt")} not included, which the provider may have charged";
        }

        output.WriteLine(line);
    }

    private static string Count(int number, string noun) => $"{number} {noun}{(number == 1 ? "" : "s")}";
}
