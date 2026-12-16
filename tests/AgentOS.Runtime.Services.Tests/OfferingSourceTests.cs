using AgentOS.Gateways.Inference;
using AgentOS.Resources;

namespace AgentOS.Runtime.Services.Tests;

public class OfferingSourceTests
{
    private const string HandWritten = """
        {"version":"2026-12-17","offerings":{"Vendor/one":{"modelFamily":"fam-a","tier":"advanced","contextWindow":128000,
          "capabilities":["toolUse"],"provider":"Vendor","apiBaseUrl":"https://example.test/v1","modelId":"one",
          "apiKeyEnv":"VENDOR_KEY","usdPerMillionInputTokens":1,"usdPerMillionOutputTokens":4}}}
        """;

    [Fact]
    public async Task AHandWrittenFileIsCheckedAndVersionedWithItsSource()
    {
        var snapshot = await new FileOfferingSource().SnapshotAsync(HandWritten);

        var catalog = OfferingCatalog.Parse(snapshot.Json);
        Assert.Equal("file@2026-12-17", catalog.Version);
        var offering = Assert.Single(catalog.Offerings);
        Assert.Equal("fam-a", offering.ModelFamily);
        Assert.Equal("advanced", offering.Tier);
        Assert.Equal(1, snapshot.Offerings);
        Assert.Empty(snapshot.Skipped);
        // The connection the file names is kept, so the same file also serves as the providers file.
        Assert.Equal(new TokenPrice(1m, 4m), ProviderConnections.Parse(snapshot.Json, _ => "key")["Vendor/one"].Price);
    }

    [Fact]
    public async Task AFileWithoutAVersionIsStampedWhenItWasTaken()
    {
        var unversioned = HandWritten.Replace("\"version\":\"2026-12-17\",", "");

        var snapshot = await new FileOfferingSource().SnapshotAsync(unversioned);

        Assert.StartsWith("file@", OfferingCatalog.Parse(snapshot.Json).Version);
    }

    [Fact]
    public async Task AFileThatIsAlreadyVersionedBySomeSourceIsNotPrefixedTwice()
    {
        var once = await new FileOfferingSource().SnapshotAsync(HandWritten);

        var twice = await new FileOfferingSource().SnapshotAsync(once.Json);

        Assert.Equal("file@2026-12-17", OfferingCatalog.Parse(twice.Json).Version);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("""{"offerings":{}}""", "names no offering")]
    [InlineData("""{"offerings":{"a/b":{"tier":"basic","contextWindow":1000}}}""", "needs \"modelFamily\"")]
    [InlineData("""{"offerings":{"a/b":{"modelFamily":"f","tier":"best","contextWindow":1000}}}""", "needs \"tier\"")]
    public async Task AWrongFileIsRefusedWithTheReason(string input, string expected)
    {
        var problem = await Assert.ThrowsAsync<OfferingCatalogException>(() => new FileOfferingSource().SnapshotAsync(input));

        Assert.Contains(expected, problem.Message);
    }

    [Fact]
    public void EverySourceNamesItselfBeforeItsVersion()
    {
        Assert.Equal("file", new FileOfferingSource().Name);
        Assert.Equal("modellattice", new ModelLatticeSource(new HttpClient(), new Uri("https://lattice.test")).Name);
    }
}
