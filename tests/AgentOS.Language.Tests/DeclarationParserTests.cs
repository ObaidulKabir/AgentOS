using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class DeclarationParserTests
{
    private static ModuleFile ParseModule(string source, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        return Parser.Parse(source, diagnostics);
    }

    [Fact]
    public void ModuleHeaderAndImport_AreParsed()
    {
        var module = ParseModule("""
            module acme.research.brief
            import std.tools.web.Search
            """, out var d);
        Assert.Empty(d.Diagnostics);
        Assert.Equal("acme.research.brief", module.ModuleName);
        Assert.Single(module.Imports);
        Assert.Equal("std.tools.web.Search", module.Imports[0].QualifiedName);
    }

    [Fact]
    public void TypeDecl_RecordForm_ParsesFieldsWithRefinements()
    {
        // From the domain model's Claim type (AOL §2).
        var module = ParseModule("""
            module m
            type Claim {
              id: Id
              statement: Text
              sources: List<Url> where size(sources) >= 1
              confidence: Score
            }
            """, out var d);
        Assert.Empty(d.Diagnostics);
        var claim = Assert.IsType<TypeDecl>(module.Declarations[0]);
        Assert.Equal("Claim", claim.Name);
        Assert.Equal(4, claim.Fields.Count);
        var sources = claim.Fields[2];
        Assert.Equal("List", sources.Type.Name);
        Assert.Equal("Url", sources.Type.TypeArguments[0].Name);
        Assert.NotNull(sources.Type.Refinement);
    }

    [Fact]
    public void TypeDecl_AliasForm_ParsesRefinement()
    {
        var module = ParseModule("module m\ntype Score = Decimal where value in 0.0..1.0", out var d);
        Assert.Empty(d.Diagnostics);
        var score = Assert.IsType<TypeDecl>(module.Declarations[0]);
        Assert.Equal("Decimal", score.AliasOf!.Name);
        Assert.NotNull(score.AliasOf.Refinement);
    }

    [Fact]
    public void ArtifactDecl_ParsesLikeResearchFindings()
    {
        var module = ParseModule("""
            module m
            artifact ResearchFindings {
              topic: Text
              claims: List<Claim> where size(claims) in 3..50
            }
            """, out var d);
        Assert.Empty(d.Diagnostics);
        var artifact = Assert.IsType<ArtifactDecl>(module.Declarations[0]);
        Assert.Equal("ResearchFindings", artifact.Name);
        Assert.Equal(2, artifact.Fields.Count);
    }

    [Fact]
    public void EnumDecl_ParsesMembers()
    {
        var module = ParseModule("module m\nenum Region { EU, UK, US }", out var d);
        Assert.Empty(d.Diagnostics);
        var e = Assert.IsType<EnumDecl>(module.Declarations[0]);
        Assert.Equal(["EU", "UK", "US"], e.Members);
    }

    [Fact]
    public void CapabilityDecl_ParsesParametersReturnTypeAndEffects()
    {
        var module = ParseModule("""
            module m
            capability GatherFindings(topic: Text) -> ResearchFindings {
              effects read.external
            }
            """, out var d);
        Assert.Empty(d.Diagnostics);
        var cap = Assert.IsType<CapabilityDecl>(module.Declarations[0]);
        Assert.Equal("GatherFindings", cap.Name);
        Assert.Single(cap.Parameters);
        Assert.Equal("Text", cap.Parameters[0].Type.Name);
        Assert.Equal("ResearchFindings", cap.ReturnType.Name);
        Assert.Equal(EffectClass.ReadExternal, cap.Effects);
    }

    [Fact]
    public void AgentDecl_ParsesRoleProvidesUsesModelAndAutonomy()
    {
        // A reduced form of the Researcher agent from AOL §2 — trimmed to what this parser
        // supports: no 'profile' or 'context' sections yet.
        var module = ParseModule(""""
            module m
            agent Researcher {
              role """
                You research a market topic and record specific, verifiable claims.
                """
              provides GatherFindings
              uses Search

              model {
                require toolUse
                require contextWindow >= 128k tokens
                prefer lowerCost
              }

              autonomy {
                allow split depth <= 1
                allow tools with effects readExternal
                allow spend <= 2 USD per assignment
                deny delegate
              }
            }
            """", out var d);
        Assert.Empty(d.Diagnostics);
        var agent = Assert.IsType<AgentDecl>(module.Declarations[0]);
        Assert.Equal("Researcher", agent.Name);
        Assert.NotNull(agent.Role);
        Assert.Equal(["GatherFindings"], agent.Provides);
        Assert.Equal(["Search"], agent.Uses);
        Assert.NotNull(agent.Model);
        Assert.Equal(3, agent.Model!.Requirements.Count);
        Assert.Equal(4, agent.Autonomy.Count);
        Assert.Equal(AutonomyVerdict.Allow, agent.Autonomy[0].Verdict);
        Assert.Equal(AutonomyVerdict.Deny, agent.Autonomy[3].Verdict);
    }

    [Fact]
    public void ApplicationDecl_ParsesInputOutputBudgetSpaceAndObjective()
    {
        // The Market Brief application shape (AOL §2), trimmed to this parser's supported subset.
        var module = ParseModule("""
            module m
            application MarketBrief {
              input topic: Text
              input deadline: Duration = 30 min

              budget {
                money <= 10 USD
                wallTime <= deadline
                warn at 80%
              }

              space Team directed {
                members Researcher, Writer
              }

              objective ProduceBrief achievement {
                work gather = GatherFindings(topic) by Researcher
                work compose = ComposeBrief(gather.output) by Writer
                  accept BriefAcceptance(gather.output)
                outcome brief = compose.output
              }
            }
            """, out var d);
        Assert.Empty(d.Diagnostics);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        Assert.Equal("MarketBrief", app.Name);
        Assert.Equal(2, app.Inputs.Count);
        Assert.NotNull(app.Budget);
        Assert.Equal(2, app.Budget!.Limits.Count);
        Assert.NotNull(app.Budget.WarnAt);
        Assert.Single(app.Spaces);
        Assert.Equal("directed", app.Spaces[0].Pattern);
        Assert.Equal(["Researcher", "Writer"], app.Spaces[0].Members);

        Assert.Single(app.Objectives);
        var objective = app.Objectives[0];
        Assert.Equal(ObjectiveKind.Achievement, objective.Kind);
        Assert.Equal(2, objective.WorkItems.Count);
        Assert.Empty(objective.WorkItems[1].AfterDependencies); // dependency here is data-flow inferred, not an explicit 'after'

        var gather = objective.WorkItems[0];
        Assert.Equal("GatherFindings", gather.CapabilityName);
        Assert.Equal("Researcher", gather.Assignee);

        var compose = objective.WorkItems[1];
        Assert.Equal("ComposeBrief", compose.CapabilityName);
        Assert.Equal("Writer", compose.Assignee);
        Assert.NotNull(compose.AcceptContract);

        Assert.NotNull(objective.Outcome);
        Assert.Equal("brief", objective.Outcome!.Value.Name);
    }

    [Fact]
    public void WorkItem_AfterSoft_ParsesAsASoftDependency()
    {
        // AOL §13 grammar: workClause = "after" name ["soft"] | ... — 'soft' is a contextual
        // keyword here (AOL Appendix B), reserved only in this position.
        var module = ParseModule("""
            module m
            application App {
              objective O achievement {
                work one = A() by Ag
                work two = B() by Ag after one soft
              }
            }
            """, out var d);
        Assert.Empty(d.Diagnostics);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        var two = app.Objectives[0].WorkItems[1];
        var dep = Assert.Single(two.AfterDependencies);
        Assert.Equal("one", dep.Name);
        Assert.True(dep.IsSoft);
    }

    [Fact]
    public void WorkItem_AfterWithoutSoft_ParsesAsAHardDependency()
    {
        var module = ParseModule("""
            module m
            application App {
              objective O achievement {
                work one = A() by Ag
                work two = B() by Ag after one
              }
            }
            """, out var d);
        Assert.Empty(d.Diagnostics);
        var app = Assert.IsType<ApplicationDecl>(module.Declarations[0]);
        var two = app.Objectives[0].WorkItems[1];
        var dep = Assert.Single(two.AfterDependencies);
        Assert.Equal("one", dep.Name);
        Assert.False(dep.IsSoft);
    }

    [Fact]
    public void UnrecognizedTopLevelConstruct_ReportsDiagnosticInsteadOfSilentlySkipping()
    {
        // A top-level 'policy' isn't a declaration kind ParseDeclaration dispatches on — only
        // 'application'/'on' bodies parse it (see Parser's doc comment).
        ParseModule("module m\npolicy p { allow x }", out var d);
        Assert.Contains(d.Diagnostics, diag => diag.Code == "AOL2003");
    }

    [Fact]
    public void MissingModuleKeyword_ReportsDiagnostic()
    {
        ParseModule("type X { a: Int }", out var d);
        Assert.Contains(d.Diagnostics, diag => diag.Code == "AOL2002");
    }
}
