using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;

namespace AgentOS.Runtime.Services.Tests;

public sealed class ApprovalRuleTimeoutTests
{
    private const string App = """
        module demo.summarize
        capability Summarize(text: Text) -> Text { effects none }
        agent Summarizer {
          role "You summarize the input."
          provides Summarize
          autonomy {
            allow call
            require approval publish by role editor within 30m
          }
        }
        application SummarizeOnce {
          requires role editor
          requires role publisher
          input text: Text
          policy Review { require approval publish by role publisher within 2h }
          objective Produce achievement {
            work summarize = Summarize(text) by Summarizer
          }
        }
        """;

    private static readonly TenantId Tenant = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);

    [Fact]
    public void DeploymentKeepsTheRoleAndDeadlineOfEachRule()
    {
        var result = Deployment.Compile(App, Tenant, Host, callers: []);
        Assert.True(result.Error is null, result.Error + ": " + string.Join("; ", result.Diagnostics.Diagnostics));
        var catalog = result.Deployment!.Catalog;
        var agent = new PrincipalId("Summarizer");

        Assert.Equal(AutonomyDecision.RequireApproval, catalog.AutonomyFor(agent, AdmissionActions.PublishArtifact));
        Assert.Equal("editor", catalog.AutonomyApprovalRoleFor(agent, AdmissionActions.PublishArtifact));
        Assert.Equal(TimeSpan.FromMinutes(30), catalog.AutonomyApprovalTimeoutFor(agent, AdmissionActions.PublishArtifact, "editor"));
        Assert.Equal(PolicyDecision.RequireApproval, catalog.PolicyFor(AdmissionActions.PublishArtifact));
        Assert.Equal("publisher", catalog.PolicyApprovalRoleFor(AdmissionActions.PublishArtifact));
        Assert.Equal(TimeSpan.FromHours(2), catalog.PolicyApprovalTimeoutFor(AdmissionActions.PublishArtifact, "publisher"));
    }

    [Theory]
    [InlineData("30m")]
    [InlineData("2h")]
    public void InvalidDeadlinesAreNotSilentlyReplacedByTheDefault(string value)
    {
        var result = Deployment.Compile(App.Replace("within " + value, "within 0m", StringComparison.Ordinal), Tenant, Host, callers: []);
        Assert.Null(result.Deployment);
        Assert.Contains(result.Diagnostics.Diagnostics, diagnostic => diagnostic.Code == "AOL3033");
    }
}
