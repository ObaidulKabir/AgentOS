using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>Grants in their locked shape, and the registry of who may call a host (ADR-0005, ADR-0046).</summary>
public class AccessTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Other = new("other");
    private static readonly PrincipalId Alice = new("corp:alice");
    private static readonly PrincipalId Bob = new("corp:bob");
    private static readonly PrincipalId Admin = new("corp:admin");
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("*", "application:MarketBrief", true)]
    [InlineData("application:*", "application:MarketBrief", true)]
    [InlineData("application:MarketBrief", "application:MarketBrief", true)]
    [InlineData("application:Market", "application:MarketBrief", false)]
    [InlineData("application:*", "execution:exec-1", false)]
    [InlineData("execution:exec-1", "execution:exec-12", false)]
    public void APatternNamesTheResourcesItShould(string pattern, string resource, bool matches) =>
        Assert.Equal(matches, ResourcePattern.Matches(pattern, resource));

    [Theory]
    [InlineData("*", true)]
    [InlineData("execution:*", true)]
    [InlineData("application:MarketBrief", true)]
    [InlineData("application:Market*", false)]
    [InlineData("Application:MarketBrief", false)]
    [InlineData("MarketBrief", false)]
    [InlineData("application:", false)]
    public void OnlyWellFormedPatternsAreValid(string pattern, bool valid) => Assert.Equal(valid, ResourcePattern.IsValid(pattern));

    [Theory]
    [InlineData("*", "application:*", true)]
    [InlineData("application:*", "application:MarketBrief", true)]
    [InlineData("application:MarketBrief", "application:*", false)]
    [InlineData("application:*", "*", false)]
    public void APatternCoversOnlyNarrowerOnes(string outer, string inner, bool covers) => Assert.Equal(covers, ResourcePattern.Covers(outer, inner));

    [Fact]
    public async Task AGrantScopedToAnApplicationStartsThatApplicationOnly()
    {
        var pipeline = Pipeline(new Grant(Acme, Alice, AdmissionActions.StartExecution, ResourcePattern.Application("summarize")));

        var allowed = await pipeline.SubmitAsync(Start("exec-1", "summarize"));
        var refused = await pipeline.SubmitAsync(Start("exec-2", "translate"));

        Assert.True(allowed.Accepted);
        Assert.False(refused.Accepted);
        Assert.Equal(AdmissionStage.Permission, refused.DecidingStage);
    }

    [Fact]
    public async Task AnExpiredGrantPermitsNothing()
    {
        var pipeline = Pipeline(new Grant(Acme, Alice, AdmissionActions.StartExecution, Expires: Now));

        var result = await pipeline.SubmitAsync(Start("exec-1", "summarize"));

        Assert.False(result.Accepted);
        Assert.Equal("no-grant", result.Rule);
    }

    [Fact]
    public async Task ARegisteredCallerIsKnownAndGrantedInItsTenantOnly()
    {
        var registry = await Registry();
        await registry.ApplyAsync(Records(grants: [new Grant(Acme, Alice, AdmissionActions.StartExecution)]), Now);
        var catalog = new AdmissionCatalog([], []).WithAccess(registry);
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), catalog, new FixedClock(Now));

        var inAcme = await pipeline.SubmitAsync(Start("exec-1", "summarize"));
        var inOther = await pipeline.SubmitAsync(Start("exec-2", "summarize", Other));

        Assert.True(inAcme.Accepted);
        Assert.False(inOther.Accepted);
        Assert.Equal(AdmissionStage.Authentication, inOther.DecidingStage);
        Assert.True(pipeline.Permits(Acme, Alice, AdmissionActions.StartExecution, [ResourcePattern.Application("summarize")]));
        Assert.False(pipeline.Permits(Acme, Alice, AdmissionActions.ReadExecution, [ResourcePattern.Execution("exec-1")]));
    }

    [Fact]
    public async Task ApplyingTheSameRecordsTwiceChangesNothing()
    {
        var store = new InMemoryAccessStore();
        var registry = await AccessRegistry.OpenAsync(store);
        var records = Records(grants: [new Grant(Acme, Alice, AdmissionActions.StartExecution)]);

        await registry.ApplyAsync(records, Now);
        await registry.ApplyAsync(records, Now);

        var stored = await store.LoadAsync();
        Assert.Single(stored.Tenants);
        Assert.Equal(3, stored.Principals.Count);
        Assert.Single(stored.Grants);
        var reopened = await AccessRegistry.OpenAsync(store);
        Assert.Equal(PrincipalKind.Service, reopened.Principal(Acme, Bob)!.Kind);
    }

    public static TheoryData<string, string> Refusals() => new()
    {
        { "unknown-tenant", "names tenant 'other', which is not registered" },
        { "unregistered", "is to a principal that is not registered there" },
        { "pattern", "needs an action and a resource that is *, kind:* or kind:name" },
        { "no-grant-right", "who does not hold access.grant" },
        { "narrower", "who does not hold access.grant" },
        { "longer", "who does not hold access.grant" },
        { "cycle", "who does not hold access.grant" },
        { "role", "names 'corp:carol', who is not registered there" },
        { "tenant-issuers", "at least one issuer" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedChangeIsNotStored(string change, string reason)
    {
        var store = new InMemoryAccessStore();
        var registry = await AccessRegistry.OpenAsync(store);
        await registry.ApplyAsync(Records(grants:
        [
            new Grant(Acme, Admin, AccessActions.Grant, ResourcePattern.Application("summarize")),
            new Grant(Acme, Admin, AdmissionActions.StartExecution, ResourcePattern.Application("summarize"), Now.AddDays(30)),
        ]), Now);
        var before = await store.LoadAsync();

        var refused = await Assert.ThrowsAsync<AccessRecordsException>(() => registry.ApplyAsync(Change(change), Now));

        Assert.Contains(reason, refused.Message);
        Assert.Equal(before, await store.LoadAsync());
        Assert.DoesNotContain(registry.GrantsOf(Acme, Alice), grant => grant.Grantor is not null);
    }

    [Fact]
    public async Task AGrantorGivesWhatItHoldsForNoLongerThanItHoldsIt()
    {
        var registry = await Registry();
        await registry.ApplyAsync(Records(grants:
        [
            new Grant(Acme, Admin, AccessActions.Grant),
            new Grant(Acme, Admin, AdmissionActions.StartExecution, ResourcePattern.Application("*"), Now.AddDays(30)),
        ]), Now);

        var given = new Grant(Acme, Alice, AdmissionActions.StartExecution, ResourcePattern.Application("summarize"), Now.AddDays(7), Admin);
        await registry.ApplyAsync(new AccessRecords([], [], [given], []), Now);

        Assert.Contains(given, registry.GrantsOf(Acme, Alice));
    }

    [Fact]
    public async Task ABoundRoleIsReported()
    {
        var registry = await Registry();

        await registry.ApplyAsync(new AccessRecords([], [], [], [new RoleBinding(Acme, "MarketBrief", "editor", [Alice], ["editors"])]), Now);

        Assert.Equal(["editor"], registry.BoundRoles(Acme, "MarketBrief"));
        Assert.Empty(registry.BoundRoles(Acme, "Other"));
    }

    private static AccessRecords Change(string change) => change switch
    {
        "unknown-tenant" => new AccessRecords([], [new AccessPrincipal(Other, Alice, PrincipalKind.Human)], [], []),
        "unregistered" => new AccessRecords([], [], [new Grant(Acme, new PrincipalId("corp:carol"), AdmissionActions.StartExecution)], []),
        "pattern" => new AccessRecords([], [], [new Grant(Acme, Alice, AdmissionActions.StartExecution, "summarize")], []),
        "no-grant-right" => new AccessRecords([], [], [new Grant(Acme, Alice, AdmissionActions.StartExecution, ResourcePattern.Application("summarize"), Grantor: Bob)], []),
        "narrower" => new AccessRecords([], [], [new Grant(Acme, Alice, AdmissionActions.StartExecution, ResourcePattern.Any, Now.AddDays(1), Admin)], []),
        "longer" => new AccessRecords([], [], [new Grant(Acme, Alice, AdmissionActions.StartExecution, ResourcePattern.Application("summarize"), Grantor: Admin)], []),
        "cycle" => new AccessRecords(
            [],
            [],
            [
                new Grant(Acme, Alice, AccessActions.Grant, Grantor: Bob),
                new Grant(Acme, Alice, AdmissionActions.CancelExecution, Grantor: Bob),
                new Grant(Acme, Bob, AccessActions.Grant, Grantor: Alice),
                new Grant(Acme, Bob, AdmissionActions.CancelExecution, Grantor: Alice),
            ],
            []),
        "role" => new AccessRecords([], [], [], [new RoleBinding(Acme, "MarketBrief", "editor", [new PrincipalId("corp:carol")], [])]),
        "tenant-issuers" => new AccessRecords([new AccessTenant(Other, [])], [], [], []),
        _ => throw new ArgumentOutOfRangeException(nameof(change)),
    };

    private static AccessRecords Records(IReadOnlyList<Grant> grants) => new(
        [new AccessTenant(Acme, ["corp"])],
        [
            new AccessPrincipal(Acme, Alice, PrincipalKind.Human),
            new AccessPrincipal(Acme, Bob, PrincipalKind.Service),
            new AccessPrincipal(Acme, Admin, PrincipalKind.Human),
        ],
        grants,
        []);

    private static async Task<AccessRegistry> Registry()
    {
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await registry.ApplyAsync(Records(grants: []), Now);
        return registry;
    }

    private static AdmissionPipeline Pipeline(params Grant[] grants) =>
        new(new InMemoryExecutionStore(), new AdmissionCatalog([Alice], grants), new FixedClock(Now));

    private static CommandEnvelope Start(string execution, string application, TenantId? tenant = null) => new(
        new CommandId("cmd-" + execution),
        "key-" + execution,
        CommandTypes.StartExecution,
        AdmissionPipeline.SupportedTypeVersion,
        new SubjectRef(SubjectKinds.Execution, execution),
        ExpectedRevision: null,
        new Principal(Alice, CommandOrigin.Human),
        tenant ?? Acme,
        new ExecutionId(execution),
        new CorrelationId("corr-" + execution),
        CausationId: null,
        new StartExecutionPayload(application));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
