using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class RequiresTests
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
    public void RequiresSource_ParsesBindingNameAndType()
    {
        var (module, d) = Parse("module m\ntype DocumentStore { x: Text }\napplication App { requires source docs: DocumentStore }");
        Assert.Empty(d.Diagnostics);
        var app = module.Declarations.OfType<ApplicationDecl>().Single();
        var r = Assert.Single(app.Requires);
        Assert.Equal(RequiresKind.Source, r.Kind);
        Assert.Equal("docs", r.Name);
        Assert.Equal("DocumentStore", r.Type!.Name);
    }

    [Fact]
    public void RequiresRole_ParsesRoleName()
    {
        var (module, d) = Parse("module m\napplication App { requires role editor }");
        Assert.Empty(d.Diagnostics);
        var app = module.Declarations.OfType<ApplicationDecl>().Single();
        var r = Assert.Single(app.Requires);
        Assert.Equal(RequiresKind.Role, r.Kind);
        Assert.Equal("editor", r.Name);
        Assert.Null(r.Type);
    }

    [Fact]
    public void RequiresSource_UnresolvedType_IsAnError()
    {
        var d = Check("module m\napplication App { requires source docs: NoSuchType }");
        Assert.Contains(d.Diagnostics, x => x.Code == "AOL3001");
    }

    [Fact]
    public void WaiverRoleMatchingDeclaredRole_ChecksCleanly()
    {
        var d = Check("""
            module m
            contract C for Text {
              remediate { request waiver from editor }
            }
            application App { requires role editor }
            """);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void WaiverRoleNotDeclaredAnywhere_IsOnlyAWarning()
    {
        var d = Check("""
            module m
            contract C for Text {
              remediate { request waiver from editor }
            }
            application App { requires role someOtherRole }
            """);
        var diag = Assert.Single(d.Diagnostics, x => x.Code == "AOL3031");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
    }

    [Fact]
    public void WaiverRole_WhenNoRolesDeclaredAnywhere_IsNotFlagged()
    {
        // The feature is simply unused here, not violated.
        var d = Check("""
            module m
            contract C for Text {
              remediate { request waiver from editor }
            }
            """);
        Assert.Empty(d.Diagnostics);
    }

    [Fact]
    public void Requires_RoundTripsThroughFormatter_WithSameCsm()
    {
        var (module, d) = Parse("""
            module m
            type DocumentStore { x: Text }
            application App {
              requires source docs: DocumentStore
              requires role editor
            }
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
    public void Requires_LowersToCsmWithKindNameAndType()
    {
        var (module, _) = Parse("""
            module m
            type DocumentStore { x: Text }
            application App {
              requires source docs: DocumentStore
              requires role editor
            }
            """);
        var checker = new Checker(module, new DiagnosticBag());
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        var app = Assert.IsType<ApplicationVersionCsm>(compiled.FindById("m/application:App"));
        Assert.Equal(2, app.Requires.Count);

        var source = app.Requires.Single(r => r.Name == "docs");
        Assert.Equal("Source", source.Kind);
        Assert.Equal("DocumentStore", source.Type!.Name);

        var role = app.Requires.Single(r => r.Name == "editor");
        Assert.Equal("Role", role.Kind);
        Assert.Null(role.Type);

        using var doc = System.Text.Json.JsonDocument.Parse(CanonicalJson.Serialize(compiled));
        var node = doc.RootElement.GetProperty("Nodes").EnumerateArray().Single(n => n.GetProperty("Kind").GetString() == "application");
        Assert.True(node.TryGetProperty("Requires", out _));
    }
}
