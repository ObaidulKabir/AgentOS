using System.Globalization;
using System.Text.Json;
using AgentOS.Abstractions;

namespace AgentOS.Cli;

/// <summary>How long a run waited for each model call, from the times of its events, so a slow step can be found.</summary>
internal static class CallTimes
{
    public static void Write(IReadOnlyList<EventEnvelope> events, TextWriter output)
    {
        var asked = new Dictionary<string, EventEnvelope>(StringComparer.Ordinal);
        foreach (var happened in events)
        {
            if (happened.Type is not (EventTypes.ModelCallIntentRecorded or EventTypes.ModelCallCompleted or EventTypes.ModelCallFailed))
            {
                continue;
            }

            using var payload = JsonDocument.Parse(happened.PayloadJson);
            var work = payload.RootElement.GetProperty("workItemName").GetString()!;
            if (happened.Type == EventTypes.ModelCallIntentRecorded)
            {
                asked[work] = happened;
            }
            else if (asked.Remove(work, out var intent))
            {
                var seconds = (happened.OccurredAt - intent.OccurredAt).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
                var offering = payload.RootElement.GetProperty("offeringId").GetString();
                var failed = happened.Type == EventTypes.ModelCallFailed ? ", failed" : "";
                output.WriteLine($"aos: time: {work} by {offering}: {seconds} s{failed}");
            }
        }
    }
}
