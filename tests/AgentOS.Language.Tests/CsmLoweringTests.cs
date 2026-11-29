using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class CsmLoweringTests
{
    private const string MarketBriefSource = """
        module acme.research.brief

        artifact ResearchFindings {
          topic: Text
        }

        artifact Brief {
          title: Text
        }

        capability GatherFindings(topic: Text) -> ResearchFindings {
          effects read.external
        }

        capability ComposeBrief(findings: ResearchFindings) -> Brief {
          effects none
        }

        agent Researcher {
          role "Researches a topic."
          provides GatherFindings
        }

        agent Writer {
          role "Writes a brief."
          provides ComposeBrief
        }

        application MarketBrief {
          input topic: Text

          objective ProduceBrief achievement {
            work gather = GatherFindings(topic) by Researcher
            work compose = ComposeBrief(gather.output) by Writer
            outcome brief = compose.output
          }
        }
        """;

    private static CompiledModule Compile(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.Empty(diagnostics.Diagnostics);
        return Lowering.Lower(module, checker.Binder);
    }

    [Fact]
    public void MarketBrief_LowersToExpectedNodeKindsAndCount()
    {
        var compiled = Compile(MarketBriefSource);
        Assert.Equal("acme.research.brief", compiled.ModuleName);
        Assert.Equal(7, compiled.Nodes.Count); // 2 artifacts + 2 capabilities + 2 agents + 1 application
    }

    [Fact]
    public void EveryNode_HasAStableIdDerivedFromModuleKindAndName()
    {
        var compiled = Compile(MarketBriefSource);
        var gather = Assert.IsType<CapabilityCsm>(compiled.FindById("acme.research.brief/capability:GatherFindings"));
        Assert.Equal("GatherFindings", gather.Name);

        var researcher = Assert.IsType<AgentDefinitionCsm>(compiled.FindById("acme.research.brief/agent:Researcher"));
        Assert.Equal("Researcher", researcher.Name);
    }

    [Fact]
    public void Agent_ProvidesCapability_ResolvesToTheCapabilitysStableId()
    {
        var compiled = Compile(MarketBriefSource);
        var researcher = Assert.IsType<AgentDefinitionCsm>(compiled.FindById("acme.research.brief/agent:Researcher"));
        Assert.Equal(["acme.research.brief/capability:GatherFindings"], researcher.ProvidesCapabilityIds);
    }

    [Fact]
    public void WorkItem_DependencyOnAnotherWorkItem_IsInferredFromMemberAccess()
    {
        var compiled = Compile(MarketBriefSource);
        var app = Assert.IsType<ApplicationVersionCsm>(compiled.FindById("acme.research.brief/application:MarketBrief"));
        var objective = Assert.Single(app.Objectives);
        var compose = objective.WorkItems.Single(w => w.Name == "compose");
        Assert.Equal(["gather"], compose.DependsOn);

        var gather = objective.WorkItems.Single(w => w.Name == "gather");
        Assert.Empty(gather.DependsOn);
    }

    [Fact]
    public void WorkItem_AfterSoftDependency_IsHardForOrderingButFlaggedAsSoft()
    {
        var compiled = Compile("""
            module m

            capability A() -> Text { effects none }
            capability B() -> Text { effects none }

            agent Ag { role "r" provides A, B }

            application App {
              objective O achievement {
                work one = A() by Ag
                work two = B() by Ag after one soft
              }
            }
            """);
        var app = Assert.IsType<ApplicationVersionCsm>(compiled.FindById("m/application:App"));
        var two = app.Objectives[0].WorkItems.Single(w => w.Name == "two");
        Assert.Equal(["one"], two.DependsOn);
        Assert.Equal(["one"], two.SoftDependsOn);

        var one = app.Objectives[0].WorkItems.Single(w => w.Name == "one");
        Assert.Empty(one.SoftDependsOn);
    }

    [Fact]
    public void WorkItem_PlainAfterDependency_IsNotFlaggedAsSoft()
    {
        var compiled = Compile(MarketBriefSource);
        var app = Assert.IsType<ApplicationVersionCsm>(compiled.FindById("acme.research.brief/application:MarketBrief"));
        var compose = app.Objectives[0].WorkItems.Single(w => w.Name == "compose");
        Assert.Equal(["gather"], compose.DependsOn);
        Assert.Empty(compose.SoftDependsOn);
    }

    [Fact]
    public void WorkItem_CapabilityReference_ResolvesToStableId()
    {
        var compiled = Compile(MarketBriefSource);
        var app = Assert.IsType<ApplicationVersionCsm>(compiled.FindById("acme.research.brief/application:MarketBrief"));
        var gather = app.Objectives[0].WorkItems.Single(w => w.Name == "gather");
        Assert.Equal("acme.research.brief/capability:GatherFindings", gather.CapabilityId);
    }

    [Fact]
    public void RefinementAndDefaultValueSources_PreserveOriginalSourceText()
    {
        var compiled = Compile("""
            module m
            type X {
              a: Int where a >= 1
              b: Int = 42
            }
            """);
        var x = Assert.IsType<DataTypeCsm>(compiled.FindById("m/type:X"));
        Assert.Equal("a >= 1", x.Fields[0].Type.RefinementSource);
        Assert.Equal("42", x.Fields[1].DefaultValueSource);
    }

    [Fact]
    public void CanonicalJson_IsDeterministicAcrossRepeatedCompiles()
    {
        var first = CanonicalJson.Serialize(Compile(MarketBriefSource));
        var second = CanonicalJson.Serialize(Compile(MarketBriefSource));
        Assert.Equal(first, second);
    }

    [Fact]
    public void CanonicalJson_ObjectKeysAreSortedAlphabetically()
    {
        var json = CanonicalJson.Serialize(Compile("module m\ntype X { a: Int }"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var nodeObj = doc.RootElement.GetProperty("Nodes")[0];
        var keys = nodeObj.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), keys);
    }

    [Fact]
    public void CanonicalJson_PreservesDerivedNodeFields_NotJustIdKindName()
    {
        // Regression test: CompiledModule.Nodes is IReadOnlyList<CsmNode>, so a naive
        // JsonSerializer.Serialize(module) call serializes each element by that DECLARED base
        // type, silently dropping every derived node's own fields down to Id/Kind/Name alone.
        // CanonicalJson.Serialize must serialize each node by its runtime type instead.
        var json = CanonicalJson.Serialize(Compile(MarketBriefSource));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var nodes = doc.RootElement.GetProperty("Nodes").EnumerateArray().ToList();

        var capability = nodes.Single(n => n.GetProperty("Kind").GetString() == "capability"
            && n.GetProperty("Name").GetString() == "GatherFindings");
        Assert.True(capability.TryGetProperty("Parameters", out _), "capability JSON is missing 'Parameters' — only base CsmNode fields were serialized");
        Assert.True(capability.TryGetProperty("ReturnType", out _));
        Assert.True(capability.TryGetProperty("Effects", out _));

        var agent = nodes.Single(n => n.GetProperty("Kind").GetString() == "agent" && n.GetProperty("Name").GetString() == "Researcher");
        Assert.True(agent.TryGetProperty("ProvidesCapabilityIds", out var provides));
        Assert.Equal("acme.research.brief/capability:GatherFindings", provides.EnumerateArray().Single().GetString());

        var app = nodes.Single(n => n.GetProperty("Kind").GetString() == "application");
        Assert.True(app.TryGetProperty("Objectives", out var objectives));
        Assert.Equal(1, objectives.GetArrayLength());
    }

    [Fact]
    public void CanonicalJson_ContainsNoWhitespaceFormatting()
    {
        var json = CanonicalJson.Serialize(Compile("module m\ntype X { a: Int }"));
        Assert.DoesNotContain("\n", json);
        Assert.DoesNotContain("  ", json);
    }
}
