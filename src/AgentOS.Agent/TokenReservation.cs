namespace AgentOS.Agent;

/// <summary>
/// Worst-case token reservation for one model call (ADR-0007). Input is estimated at four characters
/// per token; the offering's maximum output is added in full. Missing output limit means no reservation.
/// Reported usage is the sum of input and output tokens, and is unknown unless both are present.
/// </summary>
public static class TokenReservation
{
    public static long? WorstCase(string? request, long? maxOutputTokens)
    {
        if (maxOutputTokens is not { } output || output < 0)
        {
            return null;
        }

        var input = Estimate(request);
        return input > long.MaxValue - output ? long.MaxValue : input + output;
    }

    public static long Estimate(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;

    public static long? Used(int? inputTokens, int? outputTokens) =>
        inputTokens is int input && input >= 0 && outputTokens is int output && output >= 0
            ? (long)input + output
            : null;
}
