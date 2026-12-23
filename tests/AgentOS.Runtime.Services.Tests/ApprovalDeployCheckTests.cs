using AgentOS.Abstractions;
using AgentOS.Kernel.Access;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// Deployment refuses any <c>require approval</c> rule whose role is bound to no one (ADR-0056, decision 7; AC-6;
/// DevWeave AOS-W-APPROVAL-DEPLOY-CHECK).
/// </summary>
public class ApprovalDeployCheckTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("aos-host"), CommandOrigin.System);
    private static readonly PrincipalId Alice = new("alice");

    private const string AutonomyApprovalApp = """
        module demo.autonomycheck

        capability Draft(topic: Text) -> Text { effects none }

        agent Writer {
          role "Writes drafts."
          provides Draft
          autonomy {
            allow call
            require approval publish by role reviewer within 30m
          }
        }

        application ApprovalAutonomyApp {
          requires role reviewer
          input topic: Text
          objective Produce achievement {
            work draft = Draft(topic) by Writer
          }
        }
        """;

    private const string PolicyApprovalApp = """
        module demo.policycheck

        capability Draft(topic: Text) -> Text { effects none }

        agent Writer {
          role "Writes drafts."
          provides Draft
          autonomy {
            allow call
            allow publish
          }
        }

        application ApprovalPolicyApp {
          requires role publisher
          input topic: Text
          policy Review {
            require approval publish by role publisher within 2h
          }
          objective Produce achievement {
            work draft = Draft(topic) by Writer
          }
        }
        """;

    [Fact]
    public async Task AutonomyRequireApprovalWithUnboundRoleFailsDeploymentAndSucceedsOnceBound()
    {
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])],
            [new AccessPrincipal(Acme, Alice, PrincipalKind.Human)],
            [],
            []), DateTimeOffset.UtcNow);

        var refused = Deployment.Compile(AutonomyApprovalApp, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
        Assert.Null(refused.Deployment);
        Assert.NotNull(refused.Error);
        Assert.Contains("require approval publish by role reviewer", refused.Error, StringComparison.Ordinal);
        Assert.Contains("'reviewer'", refused.Error, StringComparison.Ordinal);

        // An empty binding (no principals and no groups) still counts as bound to no one.
        await registry.ApplyAsync(new AccessRecords(
            [], [], [], [new RoleBinding(Acme, "ApprovalAutonomyApp", "reviewer", [], [])]), DateTimeOffset.UtcNow);
        var stillRefused = Deployment.Compile(AutonomyApprovalApp, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
        Assert.Null(stillRefused.Deployment);
        Assert.Contains("'reviewer'", stillRefused.Error, StringComparison.Ordinal);

        // Once bound to Alice, the same application deploys.
        await registry.ApplyAsync(new AccessRecords(
            [], [], [], [new RoleBinding(Acme, "ApprovalAutonomyApp", "reviewer", [Alice], [])]), DateTimeOffset.UtcNow);
        var deployed = Deployment.Compile(AutonomyApprovalApp, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
        Assert.NotNull(deployed.Deployment);
        Assert.Null(deployed.Error);
    }

    [Fact]
    public async Task PolicyRequireApprovalWithUnboundRoleFailsDeploymentAndSucceedsOnceBound()
    {
        var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
        await registry.ApplyAsync(new AccessRecords(
            [new AccessTenant(Acme, ["local"])],
            [new AccessPrincipal(Acme, Alice, PrincipalKind.Human)],
            [],
            []), DateTimeOffset.UtcNow);

        var refused = Deployment.Compile(PolicyApprovalApp, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
        Assert.Null(refused.Deployment);
        Assert.NotNull(refused.Error);
        Assert.Contains("require approval publish by role publisher", refused.Error, StringComparison.Ordinal);
        Assert.Contains("'publisher'", refused.Error, StringComparison.Ordinal);

        await registry.ApplyAsync(new AccessRecords(
            [], [], [], [new RoleBinding(Acme, "ApprovalPolicyApp", "publisher", [Alice], [])]), DateTimeOffset.UtcNow);
        var deployed = Deployment.Compile(PolicyApprovalApp, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
        Assert.NotNull(deployed.Deployment);
        Assert.Null(deployed.Error);
    }
}
