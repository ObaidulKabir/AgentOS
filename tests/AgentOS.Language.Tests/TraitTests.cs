using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class TraitTests
{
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
    public void TraitDecl_ParsesModelAndAutonomy()
    {
        var (module, d) = Parse("""
            module m
            trait Cites {
              autonomy { deny publish where size(output.citations) == 0 }
            }
            """);
        Assert.Empty(d.Diagnostics);
        var trait = module.Declarations.OfType<TraitDecl>().Single();
        Assert.Equal("Cites", trait.Name);
        var rule = Assert.Single(trait.Autonomy);
        Assert.Equal(AutonomyVerdict.Deny, rule.Verdict);
    }

    [Fact]
    public void AgentComposingWithDeclaredTrait_ChecksCleanly()
    {
        var d = Check("""
            module m
            trait Cites { autonomy { deny publish } }
            agent A with Cites { role "x" }
            """);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void AgentComposingWithUndeclaredTrait_IsAnError()
    {
        var d = Check("module m\nagent A with NoSuchTrait { role \"x\" }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3026");
    }

    [Fact]
    public void EffectiveAutonomy_MergesAgentOwnAndTraitRules_MostRestrictiveWins()
    {
        // The trait denies 'publish'; the agent itself says nothing about it, but does allow
        // 'spend'. Effective autonomy must keep the trait's deny and the agent's own allow.
        var (module, _) = Parse("""
            module m
            trait Cites { autonomy { deny publish } }
            agent A with Cites { role "x" autonomy { allow spend } }
            """);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        var agent = Assert.IsType<AgentDefinitionCsm>(compiled.FindById("m/agent:A"));

        Assert.Contains(agent.EffectiveAutonomy, r => r.Action == "publish" && r.Verdict == "Deny");
        Assert.Contains(agent.EffectiveAutonomy, r => r.Action == "spend" && r.Verdict == "Allow");
        Assert.Equal(["m/trait:Cites"], agent.TraitIds);
    }

    [Fact]
    public void ConflictingVerdictsFromTwoTraits_KeepsTheMoreRestrictiveOne()
    {
        var (module, _) = Parse("""
            module m
            trait T1 { autonomy { allow delegate } }
            trait T2 { autonomy { deny delegate } }
            agent A with T1, T2 { role "x" }
            """);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        var agent = Assert.IsType<AgentDefinitionCsm>(compiled.FindById("m/agent:A"));
        var rule = Assert.Single(agent.EffectiveAutonomy);
        Assert.Equal("Deny", rule.Verdict);
    }

    [Fact]
    public void DenyingANamedCapability_DoesNotReplaceTheModelCallAllow()
    {
        // ADR-0037: a bare 'call' is a model call and 'call WebSearch' invokes a capability, so
        // merging them by first word would turn "may call the model" into "may not".
        var (module, _) = Parse("""
            module m
            agent A { role "x" autonomy { allow call deny call WebSearch } }
            """);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var agent = Assert.IsType<AgentDefinitionCsm>(Lowering.Lower(module, checker.Binder).FindById("m/agent:A"));

        Assert.Contains(agent.EffectiveAutonomy, r => r.Action == "call" && r.Verdict == "Allow");
        Assert.Contains(agent.EffectiveAutonomy, r => r.Action == "call WebSearch" && r.Verdict == "Deny");
    }

    [Fact]
    public void AToolRuleOfATraitThatTheAgentDoesNotKeep_IsRecorded()
    {
        // The deployment has to see it, and a trait has no node of its own (ADR-0064, point 8). Without one the module is written as before.
        static CompiledModule Compiled(string trait)
        {
            var (module, _) = Parse($$"""
                module m
                trait T { autonomy { {{trait}} } }
                agent A with T { role "x" autonomy { allow tools require approval call Refund by role manager } }
                """);
            var checker = new Checker(module, new DiagnosticBag());
            checker.Check();
            return Lowering.Lower(module, checker.Binder);
        }

        var lost = Compiled("require approval call Refund by role lead");
        Assert.Equal([new CsmAutonomyRule("RequireApproval", "call Refund by role lead", null)], Assert.IsType<AgentDefinitionCsm>(lost.FindById("m/agent:A")).ReplacedTraitToolRules);

        foreach (var kept in new[] { "require approval call Refund by role manager", "allow call Refund", "require approval publish by role lead" })
        {
            var compiled = Compiled(kept);
            Assert.Null(Assert.IsType<AgentDefinitionCsm>(compiled.FindById("m/agent:A")).ReplacedTraitToolRules);
            Assert.DoesNotContain("ReplacedTraitToolRules", CanonicalJson.Serialize(compiled), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProfileWideningADeniedCapability_IsAnError()
    {
        var d = Check("""
            module m
            agent A {
              role "x"
              autonomy { deny call WebSearch }
              profile reckless { autonomy { allow call WebSearch } }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3027");
    }

    [Fact]
    public void ProfileWideningDeniedAction_IsAnError()
    {
        // The agent (via its trait) denies 'publish'; a profile that allows it is a widening violation.
        var d = Check("""
            module m
            trait Cites { autonomy { deny publish } }
            agent A with Cites {
              role "x"
              profile reckless { autonomy { allow publish } }
            }
            """);
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3027");
    }

    [Fact]
    public void ProfileTighteningAnAllowedAction_IsNotAnError()
    {
        var d = Check("""
            module m
            agent A {
              role "x"
              autonomy { allow spend <= 5 USD }
              profile frugal { autonomy { deny spend } }
            }
            """);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void AgentExtendsBase_InheritsBaseAutonomyIntoEffective()
    {
        var (module, _) = Parse("""
            module m
            agent Base { role "x" autonomy { deny delegate } }
            agent Derived extends Base { role "y" }
            """);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        var derived = Assert.IsType<AgentDefinitionCsm>(compiled.FindById("m/agent:Derived"));
        Assert.Contains(derived.EffectiveAutonomy, r => r.Action == "delegate" && r.Verdict == "Deny");
    }

    [Fact]
    public void Trait_RoundTripsThroughFormatter_WithSameCsm()
    {
        var (module, d) = Parse("""
            module m
            trait Cites {
              model { require toolUse }
              autonomy { deny publish where size(x) == 0 }
            }
            agent A with Cites { role "x" }
            """);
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
    public void AgentCsm_SerializesTraitIdsAndEffectiveAutonomy()
    {
        var (module, _) = Parse("module m\ntrait Cites { autonomy { deny publish } }\nagent A with Cites { role \"x\" }");
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        using var doc = System.Text.Json.JsonDocument.Parse(CanonicalJson.Serialize(compiled));
        var node = doc.RootElement.GetProperty("Nodes").EnumerateArray().Single(n => n.GetProperty("Kind").GetString() == "agent");
        Assert.True(node.TryGetProperty("TraitIds", out var ids));
        Assert.Equal("m/trait:Cites", ids.EnumerateArray().Single().GetString());
        Assert.True(node.TryGetProperty("EffectiveAutonomy", out _));
    }
}
