using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Language.Tests;

/// <summary>The CSM reader is the inverse of the canonical serializer, and refuses anything else (ADR-0045).</summary>
public class CsmReaderTests
{
    // Between them, Market Brief and this module lower to every node kind and every optional part of one:
    // traits, an alias, a policy, reactions and profiles.
    private const string Rest = """
        module roundtrip
        type Ratio = Decimal where value in 0.0..1.0
        trait Cites { autonomy { deny publish } }
        capability A(x: Text) -> Text { effects none }
        workspace Repo {
          source git "https://github.com/acme/shop" at commit "0123456789abcdef0123456789abcdef01234567"
          image "mcr.microsoft.com/dotnet/sdk@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
          limits { memory 4 GB, disk 10 GB, files 10000 }
        }
        command Test in Repo {
          run ["dotnet", "test", "--no-restore", "--filter", filter]
          parameter filter: Text matching "^[A-Za-z0-9_.=&|]{0,200}$"
          hosts ["api.nuget.org"]
          timeout 10 minutes
          limits { cpu 2, memory 4 GB, output 64 KB }
        }
        agent Writer with Cites {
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

    private static string[] AllSources() => [File.ReadAllText(MarketBriefPath()), Rest];

    public static TheoryData<string> Sources() => new(AllSources());

    [Theory]
    [MemberData(nameof(Sources))]
    public void ACompiledModuleReadsBackToTheSameCanonicalText(string source)
    {
        var json = CanonicalJson.Serialize(Compile(source));

        var read = CsmReader.Read(json);

        Assert.Equal(json, CanonicalJson.Serialize(read));
    }

    [Fact]
    public void TheTwoSourcesCoverEveryNodeKind()
    {
        var kinds = AllSources().SelectMany(source => Compile(source).Nodes.Select(node => node.Kind)).ToHashSet();

        Assert.Equal(CsmReader.NodeKinds.Keys.Order(), kinds.Order());
    }

    [Fact]
    public void EveryNodeTypeHasAKindTheReaderKnows()
    {
        var types = typeof(CsmNode).Assembly.GetTypes().Where(type => type.IsSubclassOf(typeof(CsmNode)) && !type.IsAbstract);

        Assert.Equal(types.OrderBy(type => type.Name), CsmReader.NodeKinds.Values.OrderBy(type => type.Name));
    }

    [Fact]
    public void TheModuleNameAndEveryNodeSurviveTheRoundTrip()
    {
        var compiled = Compile(File.ReadAllText(MarketBriefPath()));

        var read = CsmReader.Read(CanonicalJson.Serialize(compiled));

        Assert.Equal(compiled.ModuleName, read.ModuleName);
        Assert.Equal(compiled.Nodes.Select(node => (node.Id, node.GetType())), read.Nodes.Select(node => (node.Id, node.GetType())));
        var application = Assert.Single(read.Nodes.OfType<ApplicationVersionCsm>());
        Assert.Equal(["gather", "compose"], application.Objectives.Single().WorkItems.Select(item => item.Name));
        Assert.Equal("Team", Assert.Single(application.Spaces!).Name);
    }

    [Theory]
    [InlineData("""{"ModuleName":"m","Nodes":[{"Id":"m.x","Kind":"widget","Name":"x"}]}""", "the kind 'widget'")]
    [InlineData("""{"ModuleName":"m","Nodes":[{"Id":"m.e","Kind":"enum","Members":["A"],"Name":"e","Shade":"red"}]}""", "node 0, a enum")]
    [InlineData("""{"ModuleName":"m","Nodes":[{"Id":"m.e","Kind":"enum","Name":"e"}]}""", "node 0, a enum")]
    [InlineData("""{"ModuleName":"m","Nodes":[{"Id":"m.e","Kind":"enum","Members":["A"],"Name":null}]}""", "node 0, a enum")]
    [InlineData("""{"ModuleName":"m","Nodes":[{"Id":"m.e","Kind":"enum","Members":["A"],"Name":"e"},{"Id":"m.e","Kind":"enum","Members":["B"],"Name":"e"}]}""", "two nodes have the id 'm.e'")]
    [InlineData("""{"ModuleName":"m","Nodes":[],"Version":2}""", "the field 'Version'")]
    [InlineData("""{"Nodes":[]}""", "no module name")]
    [InlineData("""[]""", "not a JSON object")]
    [InlineData("""{"ModuleName":"m","Nodes":[""", "not JSON")]
    public void TextThatIsNotCanonicalCsmIsRefusedWithTheReason(string json, string reason)
    {
        var refused = Assert.Throws<CsmFormatException>(() => CsmReader.Read(json));

        Assert.Contains(reason, refused.Message);
    }

    [Fact]
    public void ReorderedOrSpacedTextIsNotCanonical()
    {
        var json = CanonicalJson.Serialize(Compile(Rest));
        var spaced = json.Replace("\"ModuleName\":", "\"ModuleName\": ", StringComparison.Ordinal);

        var refused = Assert.Throws<CsmFormatException>(() => CsmReader.Read(spaced));

        Assert.Contains("not in canonical form", refused.Message);
    }

    private static CompiledModule Compile(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.Message)));
        return Lowering.Lower(module, checker.Binder);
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
