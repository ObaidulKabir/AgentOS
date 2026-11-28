using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class ReactionPolicyProfileTests
{
    private const string Module = """
        module m
        capability A(x: Text) -> Text { effects none }
        agent Writer {
          role "x"
          provides A
          model { require tier >= standard }
          profile fast {
            model { require tier >= standard }
            autonomy { allow spend <= 1 USD }
          }
        }
        application App {
          input topic: Text
          objective O achievement {
            work w = A(topic) by Writer
          }

          on Budget.ThresholdReached where event.scope == execution {
            switch Writer to profile fast
          }
          on WorkItem.Failed {
            notify initiator
            request revision of w
          }

          policy residency {
            deny allocate where provider.region != 'EU'
          }
        }
        """;

    private static (ModuleFile Module, DiagnosticBag Diags) Parse(string source)
    {
        var d = new DiagnosticBag();
        return (Parser.Parse(source, d), d);
    }

    private static DiagnosticBag Check(string source)
    {
        var (module, d) = Parse(source);
        Assert.Empty(d.Diagnostics);
        new Checker(module, d).Check();
        return d;
    }

    [Fact]
    public void AgentProfile_Parses()
    {
        var (module, d) = Parse(Module);
        Assert.Empty(d.Diagnostics);
        var writer = module.Declarations.OfType<AgentDecl>().Single();
        var profile = Assert.Single(writer.Profiles);
        Assert.Equal("fast", profile.Name);
        Assert.NotNull(profile.Model);
        Assert.Single(profile.Autonomy);
    }

    [Fact]
    public void Reactions_ParseEventTypeGuardAndCommands()
    {
        var (module, d) = Parse(Module);
        Assert.Empty(d.Diagnostics);
        var app = module.Declarations.OfType<ApplicationDecl>().Single();
        Assert.Equal(2, app.Reactions.Count);

        var r1 = app.Reactions[0];
        Assert.Equal("Budget.ThresholdReached", r1.EventType);
        Assert.NotNull(r1.Where);
        var cmd = Assert.Single(r1.Commands);
        Assert.Equal("switch", cmd.Kind);
        Assert.Equal(["Writer", "fast"], cmd.Args);

        var r2 = app.Reactions[1];
        Assert.Equal(2, r2.Commands.Count);
        Assert.Equal("notify", r2.Commands[0].Kind);
        Assert.Equal("request revision", r2.Commands[1].Kind);
        Assert.Equal(["w"], r2.Commands[1].Args);
    }

    [Fact]
    public void Policy_ParsesRequireApprovalAndDenyRules()
    {
        var (module, d) = Parse("module m\napplication A { policy p { require approval cancel\n deny delegate } }");
        Assert.Empty(d.Diagnostics);
        var app = module.Declarations.OfType<ApplicationDecl>().Single();
        var policy = Assert.Single(app.Policies);
        Assert.Equal(AutonomyVerdict.RequireApproval, policy.Rules[0].Verdict);
        Assert.Equal(AutonomyVerdict.Deny, policy.Rules[1].Verdict);
    }

    [Fact]
    public void WellFormedReactions_CheckCleanly()
    {
        var d = Check(Module);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void SwitchToUndeclaredAgent_IsAnError()
    {
        var d = Check(Module.Replace("switch Writer to profile fast", "switch NoSuchAgent to profile fast"));
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3020");
    }

    [Fact]
    public void SwitchToUndeclaredProfile_IsAnError()
    {
        var d = Check(Module.Replace("switch Writer to profile fast", "switch Writer to profile slow"));
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3021");
    }

    [Fact]
    public void ActivateUnknownObjective_IsAnError()
    {
        var d = Check(Module.Replace("notify initiator", "activate NoSuchObjective"));
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3023");
    }

    [Fact]
    public void RequestRevisionOfUnknownWorkItem_IsAnError()
    {
        var d = Check(Module.Replace("request revision of w", "request revision of noSuchWork"));
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3024");
    }

    [Fact]
    public void UnknownEventFamily_IsOnlyAWarning()
    {
        var d = Check(Module.Replace("Budget.ThresholdReached", "Mystery.Thing"));
        var diag = Assert.Single(d.Diagnostics, x => x.Code == "AOL3022");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
    }

    [Fact]
    public void DuplicateProfileName_IsAnError()
    {
        var d = Check("""
            module m
            agent A {
              role "x"
              profile fast { autonomy { allow x } }
              profile fast { autonomy { allow y } }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3025");
    }

    [Fact]
    public void RoundTripsThroughFormatter_WithSameCsm()
    {
        var (module, d) = Parse(Module);
        Assert.Empty(d.Diagnostics);
        var once = ModulePrinter.Print(module);
        var (reparsed, d2) = Parse(once);
        Assert.Empty(d2.Diagnostics);
        Assert.Equal(once, ModulePrinter.Print(reparsed));

        static string Csm(ModuleFile m)
        {
            var dd = new DiagnosticBag();
            var checker = new Checker(m, dd);
            checker.Check();
            Assert.False(dd.HasErrors);
            return CanonicalJson.Serialize(Lowering.Lower(m, checker.Binder));
        }
        Assert.Equal(Csm(module), Csm(reparsed));
    }

    [Fact]
    public void LowersToCsmWithProfilesReactionsAndPolicies()
    {
        var (module, _) = Parse(Module);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);

        var writer = Assert.IsType<AgentDefinitionCsm>(compiled.FindById("m/agent:Writer"));
        var profile = Assert.Single(writer.Profiles);
        Assert.Equal("fast", profile.Name);

        var app = Assert.IsType<ApplicationVersionCsm>(compiled.FindById("m/application:App"));
        Assert.Equal(2, app.Reactions.Count);
        Assert.Equal("Budget.ThresholdReached", app.Reactions[0].EventType);
        Assert.NotNull(app.Reactions[0].WhereSource);
        Assert.Single(app.Policies);

        using var doc = System.Text.Json.JsonDocument.Parse(CanonicalJson.Serialize(compiled));
        var node = doc.RootElement.GetProperty("Nodes").EnumerateArray().Single(n => n.GetProperty("Kind").GetString() == "application");
        Assert.True(node.TryGetProperty("Reactions", out _));
        Assert.True(node.TryGetProperty("Policies", out _));
    }
}
