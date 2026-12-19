namespace AgentOS.Gateways.Inference;

/// <summary>
/// An answer that ran into its output limit is incomplete, so it is a failed call: publishing it would pass on part of
/// an artifact, or a tool request with cut-off arguments. It is not a transport failure, so it does not move the
/// fallback chain (ADR-0048).
/// </summary>
internal static class AnswerLimit
{
    public static InferenceException Exceeded(string offeringId, ProviderConnection connection) =>
        new($"Offering '{offeringId}' was cut off at its output limit"
            + (connection.MaxOutputTokens is { } limit ? $" of {limit} tokens" : "")
            + "; set a higher \"maxOutputTokens\" for it in the providers file.");
}
