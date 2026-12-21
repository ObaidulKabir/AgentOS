using AgentOS.Gateways.Inference;

namespace AgentOS.Gateways.Tests;

public class ProviderConnectionsTests
{
    private static readonly Func<string, string?> Environment = name => name == "OPENROUTER_API_KEY" ? "sk-or-secret" : null;

    [Fact]
    public void ReadsEachOfferingsConnectionAndTakesTheKeyFromTheEnvironment()
    {
        var connections = ProviderConnections.Parse("""
            {
              "offerings": {
                "brief": { "apiBaseUrl": "https://openrouter.ai/api/v1", "modelId": "openai/gpt-4o-mini", "apiKeyEnv": "OPENROUTER_API_KEY" },
                "local": { "apiBaseUrl": "http://localhost:11434/v1", "modelId": "llama3", "apiKeyEnv": "OPENROUTER_API_KEY" }
              }
            }
            """, Environment);

        Assert.Equal(["brief", "local"], connections.Keys.Order().ToArray());
        Assert.Equal(new Uri("https://openrouter.ai/api/v1"), connections["brief"].ApiBaseUrl);
        Assert.Equal("openai/gpt-4o-mini", connections["brief"].ModelId);
        Assert.Equal(InferenceAdapterKind.OpenAiCompatible, connections["brief"].Adapter);
    }

    [Fact]
    public void ReadsAnAnthropicMessagesAdapterAndTakesItsKeyFromTheEnvironment()
    {
        var connections = ProviderConnections.Parse("""
            {
              "offerings": {
                "claude": {
                  "adapter": "anthropic-messages",
                  "apiBaseUrl": "https://api.anthropic.com/v1",
                  "modelId": "claude-sonnet-4-5",
                  "apiKeyEnv": "ANTHROPIC_API_KEY"
                }
              }
            }
            """, name => name == "ANTHROPIC_API_KEY" ? "sk-ant-secret" : null);

        Assert.Equal(InferenceAdapterKind.AnthropicMessages, connections["claude"].Adapter);
        Assert.Equal(new Uri("https://api.anthropic.com/v1"), connections["claude"].ApiBaseUrl);
        Assert.Equal("claude-sonnet-4-5", connections["claude"].ModelId);
        Assert.DoesNotContain("sk-ant-secret", connections["claude"].ToString());
    }

    [Fact]
    public void ReadsAnOfferingsPrice()
    {
        var connections = ProviderConnections.Parse("""
            {"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY",
                                     "usdPerMillionInputTokens": 0.15, "usdPerMillionOutputTokens": 0.6}}}
            """, Environment);

        Assert.Equal(new TokenPrice(0.15m, 0.6m), connections["brief"].Price);
        Assert.Null(connections["brief"].MaxOutputTokens);
        Assert.Null(connections["brief"].ReasoningEffort);
    }

    [Fact]
    public void ReadsAnOfferingsOutputLimitAndReasoningEffort()
    {
        var connections = ProviderConnections.Parse("""
            {"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "maxOutputTokens": 16000,
                                     "reasoningEffort": "low"}}}
            """, Environment);

        Assert.Equal(16000, connections["brief"].MaxOutputTokens);
        Assert.Equal("low", connections["brief"].ReasoningEffort);
    }

    [Theory]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "usdPerMillionInputTokens": 1}}}""",
        "offering 'brief' needs both")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "usdPerMillionInputTokens": 1, "usdPerMillionOutputTokens": -1}}}""",
        "offering 'brief' needs both")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "maxOutputTokens": 0}}}""",
        "offering 'brief' needs \"maxOutputTokens\"")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "maxOutputTokens": 1.5}}}""",
        "offering 'brief' needs \"maxOutputTokens\"")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "maxOutputTokens": "16000"}}}""",
        "offering 'brief' needs \"maxOutputTokens\"")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "reasoningEffort": 1}}}""",
        "offering 'brief' needs \"reasoningEffort\"")]
    [InlineData("""{"offerings": {"brief": {"adapter": "anthropic-messages", "apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY", "reasoningEffort": "low"}}}""",
        "offering 'brief' has a \"reasoningEffort\"")]
    [InlineData("not json", "provider connections are not valid JSON")]
    [InlineData("""{"offerings": {}}""", "provider connections name no offering")]
    [InlineData("""{"models": {}}""", "provider connections need an \"offerings\" object")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "apiKeyEnv": "OPENROUTER_API_KEY"}}}""", "offering 'brief' needs \"modelId\"")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "MISSING_KEY"}}}""",
        "offering 'brief' needs the environment variable MISSING_KEY, which is not set")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY"}}}""",
        "offering 'brief' has an apiBaseUrl that is not an absolute URL")]
    [InlineData("""{"offerings": {"brief": {"apiBaseUrl": "http://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY"}}}""",
        "offering 'brief' has an apiBaseUrl that must use https, or http on this machine only")]
    [InlineData("""{"offerings": {"brief": {"adapter": "gemini", "apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKeyEnv": "OPENROUTER_API_KEY"}}}""",
        "offering 'brief' has an unknown adapter")]
    public void AProblemSaysWhichOfferingAndWhatToFix(string json, string expected)
    {
        var problem = Assert.Throws<ProviderConfigurationException>(() => ProviderConnections.Parse(json, Environment));

        Assert.StartsWith(expected, problem.Message);
    }

    [Fact]
    public void AKeyWrittenIntoTheFileIsRefusedAndNotRepeated()
    {
        var problem = Assert.Throws<ProviderConfigurationException>(() => ProviderConnections.Parse("""
            {"offerings": {"brief": {"apiBaseUrl": "https://x.test/v1", "modelId": "m", "apiKey": "sk-pasted-by-mistake"}}}
            """, Environment));

        Assert.Contains("put the key in an environment variable", problem.Message);
        Assert.DoesNotContain("sk-pasted-by-mistake", problem.Message);
    }
}
