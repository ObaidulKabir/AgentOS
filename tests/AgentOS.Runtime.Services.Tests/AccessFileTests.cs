using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Runtime.Services;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>The bootstrap file seeds the access registry, and a deployment reports roles nothing binds (ADR-0046).</summary>
public class AccessFileTests
{
    private const string Bootstrap = """
        {
          "tenants": [{ "id": "acme", "issuers": ["corp"] }],
          "principals": [
            { "tenant": "acme", "id": "corp:admin", "kind": "human" },
            { "tenant": "acme", "id": "corp:crm", "kind": "service" }
          ],
          "grants": [
            { "tenant": "acme", "principal": "corp:admin", "action": "access.grant" },
            { "tenant": "acme", "principal": "corp:admin", "action": "execution.start" },
            { "tenant": "acme", "principal": "corp:crm", "action": "execution.start", "resource": "application:MarketBrief",
              "expires": "2027-06-30T00:00:00Z", "grantor": "corp:admin" }
          ],
          "roles": [{ "tenant": "acme", "application": "MarketBrief", "role": "editor", "principals": ["corp:admin"], "groups": ["editors"] }]
        }
        """;

    [Fact]
    public async Task TheBootstrapFileSeedsTheRegistry()
    {
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());

        await registry.ApplyAsync(AccessFile.Parse(Bootstrap), new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal(PrincipalKind.Service, registry.Principal(new TenantId("acme"), new PrincipalId("corp:crm"))!.Kind);
        var given = Assert.Single(registry.GrantsOf(new TenantId("acme"), new PrincipalId("corp:crm")));
        Assert.Equal(ResourcePattern.Application("MarketBrief"), given.Resource);
        Assert.Equal(new DateTimeOffset(2027, 6, 30, 0, 0, 0, TimeSpan.Zero), given.Expires);
        Assert.Equal(new PrincipalId("corp:admin"), given.Grantor);
        Assert.Equal(["editor"], registry.BoundRoles(new TenantId("acme"), "MarketBrief"));
    }

    [Theory]
    [InlineData("""{"grants":[{"tenant":"acme","principal":"corp:a","action":"execution.start","conditions":"input.size < 10"}]}""", "has conditions, which are not evaluated yet")]
    [InlineData("""{"principals":[{"tenant":"acme","id":"corp:a","kind":"robot"}]}""", "a principal is a human or a service")]
    [InlineData("""{"grants":[{"tenant":"acme","principal":"corp:a","action":"execution.start","expires":"2027-01-01T00:00:00"}]}""", "a time with its offset")]
    [InlineData("""{"tenants":[{"id":"acme","issuers":[]}]}""", "at least one issuer alias")]
    [InlineData("""{"tenants":[{"id":"acme","issuers":["corp"],"region":"eu"}]}""", "has the field 'region'")]
    [InlineData("""{"users":[]}""", "has the field 'users'")]
    [InlineData("""{"grants":{}}""", "\"grants\" must be a list")]
    public void AnAccessFileItCannotReadExactlyIsRefused(string json, string reason)
    {
        var refused = Assert.Throws<AccessFileException>(() => AccessFile.Parse(json));

        Assert.Contains(reason, refused.Message);
    }

    [Fact]
    public void ARequiredRoleWithoutABindingIsReported()
    {
        var unbound = Compile(boundRoles: null);
        var bound = Compile(boundRoles: name => name == "MarketBrief" ? new HashSet<string> { "editor" } : new HashSet<string>());

        Assert.Contains(unbound.Warnings, warning => warning.StartsWith("role 'editor' that application 'MarketBrief' requires has no binding", StringComparison.Ordinal));
        Assert.DoesNotContain(bound.Warnings, warning => warning.StartsWith("role 'editor'", StringComparison.Ordinal));
    }

    [Fact]
    public void CallersMayReadWhatTheyStart()
    {
        var deployment = Compile(boundRoles: null);

        Assert.True(deployment.Catalog.HasGrant(
            new TenantId("acme"), new PrincipalId("operator"), AdmissionActions.ReadExecution, [ResourcePattern.Execution("exec-1")], DateTimeOffset.UtcNow));
    }

    private static Deployment Compile(Func<string, IReadOnlySet<string>>? boundRoles)
    {
        var compilation = Deployment.Compile(
            File.ReadAllText(MarketBriefPath()),
            new TenantId("acme"),
            new Principal(new PrincipalId("aos-host"), CommandOrigin.System),
            [new PrincipalId("operator")],
            boundRoles: boundRoles);
        return compilation.Deployment ?? throw new InvalidOperationException(compilation.Error);
    }

    private static string MarketBriefPath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol");
    }
}
