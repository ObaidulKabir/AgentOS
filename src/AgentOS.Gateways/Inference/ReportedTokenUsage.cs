using System.Text.Json;

namespace AgentOS.Gateways.Inference;

/// <summary>Token counts a provider reports on a completion, and the cost those counts make at a known price.</summary>
internal static class ReportedTokenUsage
{
    public static (int? Input, int? Output) Read(string body, string inputName, string outputName)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            return (Count(usage, inputName), Count(usage, outputName));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public static decimal? Cost(int? input, int? output, TokenPrice? price) =>
        price is not null && input is int prompt && output is int completion
            ? ((prompt * price.InputUsdPerMillion) + (completion * price.OutputUsdPerMillion)) / 1_000_000m
            : null;

    private static int? Count(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : null;
}
