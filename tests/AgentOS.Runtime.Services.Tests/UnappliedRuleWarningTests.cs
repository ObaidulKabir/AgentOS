using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Runtime.Services;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// A rule that a run does not apply as written is reported when the application is deployed. Each case below was once
/// accepted in silence. The other half is as important: a rule that is applied is not reported.
/// </summary>
public class UnappliedRuleWarningTests
{
    private static readonly PrincipalId Agent = new("Worker");

    [Theory]
    [InlineData("deny publish where size(output) == 0", "'deny publish where size(output) == 0' of agent 'Worker' applies to every 'publish': its condition is not evaluated yet")]
    [InlineData("deny publish Brief", "'deny publish Brief' of agent 'Worker' applies to every 'publish': only 'publish' as a whole is checked")]
    [InlineData("require approval publish where size(output) == 0", "'require approval publish where size(output) == 0' of agent 'Worker' applies to every 'publish': its condition is not evaluated yet")]
    [InlineData("deny message Other where size(output) == 0", "'deny message Other where size(output) == 0' of agent 'Worker' applies to every 'message': its condition is not evaluated yet")]
    public void ADenyOrApprovalThatIsWiderThanWrittenIsReported(string rule, string expected)
    {
        var deployment = Deploy(Module(autonomy: ["allow call", rule]));

        Assert.Equal(["autonomy rule " + expected], deployment.Warnings);
        Assert.Contains(
            deployment.Catalog.AutonomyFor(Agent, rule.Contains("message", StringComparison.Ordinal) ? AdmissionActions.MessageTo("Other") : AdmissionActions.PublishArtifact),
            new[] { AutonomyDecision.Deny, AutonomyDecision.RequireApproval });
    }

    [Theory]
    [InlineData("allow publish where size(output) > 0", "its condition is not evaluated yet")]
    [InlineData("allow publish Brief", "only 'publish' as a whole is checked")]
    public void AnAllowThatIsNotInstalledIsReported(string rule, string reason)
    {
        var deployment = Deploy(Module(autonomy: ["allow call", rule]));

        Assert.Equal([$"autonomy rule '{rule}' of agent 'Worker' is not installed, so it allows nothing: {reason}"], deployment.Warnings);
        Assert.Equal(AutonomyDecision.DefaultDeny, deployment.Catalog.AutonomyFor(Agent, AdmissionActions.PublishArtifact));
    }

    [Fact]
    public void AConditionalPolicyAllowIsReportedAsLimitingNothing()
    {
        var deployment = Deploy(Module(application: "policy Keep { allow publish where size(output) > 0 }"));

        Assert.Equal(
            ["policy rule 'allow publish where size(output) > 0' of application 'App' is not installed, so it limits nothing: its condition is not evaluated yet"],
            deployment.Warnings);
        Assert.Equal(PolicyDecision.Allow, deployment.Catalog.PolicyFor(AdmissionActions.PublishArtifact));
    }

    [Fact]
    public void ADelegationAllowIsReportedBecauseARunOffersNoWayToDelegate()
    {
        var deployment = Deploy(Module(autonomy: ["allow call", "allow publish", "allow delegate depth <= 1"]));

        Assert.Equal(
            ["autonomy rule 'allow delegate depth <= 1' of agent 'Worker' has no effect yet: the rule is checked, but a run gives an agent no way to delegate"],
            deployment.Warnings);
    }

    [Theory]
    [InlineData("allow message Other", "allow message Third", "message")]
    [InlineData("require approval publish by role editor", "require approval publish by role legal", "publish")]
    [InlineData("deny message Other", "allow message Third", "message")]
    public void ARuleLostToAnotherThatCoversSomethingElseIsReported(string kept, string lost, string action)
    {
        var deployment = Deploy(Module(autonomy: ["allow call", kept, lost]));

        Assert.Equal([$"autonomy rule '{lost}' of agent 'Worker' is not installed: an agent keeps one rule for '{action}', and that is '{kept}'"], deployment.Warnings);
    }

    [Fact]
    public void ABaseAgentsLostRuleIsReported()
    {
        var deployment = Deploy(Module(
            autonomy: ["allow call", "allow publish", "allow message Other"],
            extends: "extends Base",
            declarations: "agent Base {\n  role \"Base.\"\n  autonomy { allow message Third }\n}"));

        Assert.Equal(
            ["autonomy rule 'allow message Third' of agent 'Worker' is not installed: an agent keeps one rule for 'message', and that is 'allow message Other'"],
            deployment.Warnings);
    }

    [Theory]
    [InlineData("allow publish", "deny publish")]
    [InlineData("allow publish", "require approval publish by role editor within 4h")]
    [InlineData("allow message Other", "deny delegate")]
    [InlineData("allow split depth <= 2", "allow split depth <= 1")]
    [InlineData("allow ask by role editor", "allow ask by role editor within 30m")]
    [InlineData("allow message Other", "allow publish")]
    public void RulesThatAreAppliedAsWrittenAreNotReported(string first, string second) =>
        Assert.Empty(Deploy(Module(autonomy: ["allow call", first, second])).Warnings);

    [Fact]
    public void AutonomyInsideAProfileIsReported()
    {
        var deployment = Deploy(Module(agent: "profile fast {\n    model { require tier >= standard }\n    autonomy { deny publish }\n  }"));

        Assert.Equal(
            ["rule 'deny publish' of profile 'fast' of agent 'Worker' is not enforced yet: switching to a profile changes only the model, so the agent keeps its own rules"],
            deployment.Warnings);
    }

    [Fact]
    public void APreferenceThatSelectionDoesNotUseIsReportedAndLowerCostIsNot()
    {
        var deployment = Deploy(Module(agent: """
            model {
                require contextWindow >= 128k tokens
                prefer lowerCost
                prefer lowLatency
              }
              profile fast { model { prefer tier >= premium } }
            """));

        Assert.Equal(
            [
                "'prefer lowLatency' of agent 'Worker' is not used yet: model selection takes the lowest listed price of the models that meet every 'require'",
                "'prefer tier >= premium' of profile 'fast' of agent 'Worker' is not used yet: model selection takes the lowest listed price of the models that meet every 'require'",
            ],
            deployment.Warnings);
    }

    [Fact]
    public void AnObjectiveAndAnApplicationThatNeverRunAreReported()
    {
        var deployment = Deploy(Module(
            later: "objective Later achievement {\n    work two = Do(text) by Worker\n  }\n  objective Watch maintenance {\n    work three = Do(text) by Worker\n  }",
            after: "application Second {\n  input text: Text\n  objective Only achievement {\n    work four = Do(text) by Worker\n  }\n}"));

        Assert.Equal(
            [
                "application 'Second' is not run: only the first application of a module is, 'App'",
                "objective 'Later' is not run: only the first achievement objective of an application is, 'Produce'",
                "objective 'Watch' is not run: only the first achievement objective of an application is, 'Produce'",
            ],
            deployment.Warnings);
        Assert.Equal(["one"], deployment.Plan.Select(item => item.WorkItemName));
    }

    [Fact]
    public void ASoftDependencyARequiredSourceAndABudgetFloorAreReported()
    {
        var deployment = Deploy(Module(
            application: "requires source notes: Text\n  budget { modelCalls >= 5 }",
            work: "work next = Do(text) by Worker after one soft"));

        Assert.Equal(
            [
                "'after one soft' of work item 'next' is treated as 'after one': the item always waits for 'one'",
                "source 'notes' that application 'App' requires is not connected yet, so no agent is given it",
                "budget limit 'modelCalls >= 5' is not enforced: only an upper limit, written '<=', is",
            ],
            deployment.Warnings);
    }

    [Fact]
    public void AReassignStepIsReportedLikeTheOtherRemediationStepsThatDoNotRun()
    {
        var deployment = Deploy(Module(
            declarations: "evaluator Fits(subject: Text) -> Score\n  implemented by dotnet \"Acme.Fits\"\n  effects none\n\ncontract Good() for Text {\n  require Fits(subject) == 1.0\n  remediate {\n    revise max 1\n    reassign\n    fail\n  }\n}",
            accept: "accept Good()"));

        Assert.Contains("quality gate 'Good' of work item 'one': remediation step 'reassign' is not run yet", deployment.Warnings);
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("'revise'", StringComparison.Ordinal) || warning.Contains("'fail'", StringComparison.Ordinal));
    }

    private static Deployment Deploy(string source)
    {
        var host = new Principal(new PrincipalId("aos-test"), CommandOrigin.System);
        var compiled = Deployment.Compile(source, new TenantId("local"), host, callers: [], boundRoles: _ => new HashSet<string> { "editor", "legal", "approver" });
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    private static string Module(
        string[]? autonomy = null, string agent = "", string extends = "", string declarations = "", string application = "", string work = "", string accept = "", string later = "", string after = "") =>
        $$"""
        module demo.unapplied

        capability Do(text: Text) -> Text { effects none }

        {{declarations}}

        agent Other { role "Other." }
        agent Third { role "Third." }

        agent Worker {{extends}} {
          role "Work."
          provides Do
          {{agent}}
          autonomy {
            {{string.Join("\n    ", autonomy ?? ["allow call", "allow publish"])}}
          }
        }

        application App {
          requires role editor
          requires role legal
          input text: Text
          {{application}}

          objective Produce achievement {
            work one = Do(text) by Worker {{accept}}
            {{work}}
          }

          {{later}}
        }

        {{after}}
        """;
}
