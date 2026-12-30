using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Kernel.Access;

namespace AgentOS.Api.Tests;

/// <summary>
/// API host refuses to start an application whose <c>require approval</c> rule names a role bound to no one
/// (ADR-0056, decision 7; AC-6; DevWeave AOS-W-APPROVAL-DEPLOY-CHECK).
/// </summary>
public class ApprovalDeployHostTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("aos-host"), CommandOrigin.System);
    private static readonly PrincipalId Alice = new("alice");

    private const string AppSource = """
        module demo.hostcheck

        capability Draft(topic: Text) -> Text { effects none }

        agent Writer {
          role "Writes drafts."
          provides Draft
          autonomy {
            allow call
            require approval publish by role reviewer within 30m
          }
        }

        application HostApprovalApp {
          requires role reviewer
          input topic: Text
          objective Produce achievement {
            work draft = Draft(topic) by Writer
          }
        }
        """;

    [Fact]
    public async Task HostSourceRefusesToDeployWhenARuleAboutToolsWouldNotProtect()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aos-tool-rule-{Guid.NewGuid():n}.aol");
        await File.WriteAllTextAsync(path, AppSource.Replace("require approval publish by role reviewer within 30m", "deny tools with effects write.*", StringComparison.Ordinal));
        try
        {
            var refused = await HostedSource.OpenAsync(path, Acme, Host, [Alice]);

            Assert.Null(refused.Compilation!.Deployment);
            Assert.Contains("autonomy rule 'deny tools with effects write . *' of agent 'Writer' cannot be enforced", refused.Compilation.Error, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task HostSourceRefusesToDeployWhenApprovalRoleIsUnboundAndDeploysWhenBound()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aos-approval-deploy-{Guid.NewGuid():n}.aol");
        await File.WriteAllTextAsync(path, AppSource);
        try
        {
            var registry = await AccessRegistry.OpenAsync(new InMemoryAccessStore());
            await registry.ApplyAsync(new AccessRecords(
                [new AccessTenant(Acme, ["local"])],
                [new AccessPrincipal(Acme, Alice, PrincipalKind.Human)],
                [],
                []), DateTimeOffset.UtcNow);

            var refused = await HostedSource.OpenAsync(path, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
            Assert.NotNull(refused.Compilation);
            Assert.Null(refused.Compilation!.Deployment);
            Assert.NotNull(refused.Compilation.Error);
            Assert.Contains("require approval publish by role reviewer", refused.Compilation.Error, StringComparison.Ordinal);
            Assert.Contains("'reviewer'", refused.Compilation.Error, StringComparison.Ordinal);

            await registry.ApplyAsync(new AccessRecords(
                [], [], [], [new RoleBinding(Acme, "HostApprovalApp", "reviewer", [Alice], [])]), DateTimeOffset.UtcNow);
            var allowed = await HostedSource.OpenAsync(path, Acme, Host, [Alice], boundRoles: app => registry.BoundRoles(Acme, app));
            Assert.NotNull(allowed.Compilation?.Deployment);
            Assert.Null(allowed.Compilation!.Error);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
