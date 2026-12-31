using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Language.Tests;

public class DeclaredAttemptsLimitTests
{
    [Fact]
    public void ApplicationAndPolicyAttemptLimitsParseCheckLowerToCsmAndFormat()
    {
        const string source = """
            module acme.demo

            application Demo {
              attempts max 2
              policy strict {
                deny delegate
                attempts max 1
              }
            }
            """;

        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();

        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.Message)));
        var appDecl = Assert.Single(module.Declarations.OfType<ApplicationDecl>());
        Assert.Equal(2, appDecl.AttemptsLimit?.MaxAttempts);
        var policyDecl = Assert.Single(appDecl.Policies);
        Assert.Equal(1, policyDecl.AttemptsLimit?.MaxAttempts);
        Assert.Single(policyDecl.Rules);

        var csm = Lowering.Lower(module, checker.Binder);
        var appCsm = Assert.Single(csm.Nodes.OfType<ApplicationVersionCsm>());
        Assert.Equal(2, appCsm.MaxModelCallAttempts);
        var policyCsm = Assert.Single(appCsm.Policies);
        Assert.Equal(1, policyCsm.MaxModelCallAttempts);

        var printed = ModulePrinter.Print(module);
        Assert.Contains("attempts max 2", printed);
        Assert.Contains("attempts max 1", printed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ApplicationAttemptLimitBelowOneIsACompilerError(int limit)
    {
        var source = $$"""
            module acme.demo
            application Demo {
              attempts max {{limit}}
            }
            """;

        var diagnostics = Compile(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3054" && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void PolicyAttemptLimitBelowOneIsACompilerError(int limit)
    {
        var source = $$"""
            module acme.demo
            application Demo {
              policy strict {
                attempts max {{limit}}
              }
            }
            """;

        var diagnostics = Compile(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3054" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void DuplicateAttemptLimitInApplicationIsAnError()
    {
        const string source = """
            module acme.demo
            application Demo {
              attempts max 2
              attempts max 3
            }
            """;

        var diagnostics = Compile(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3055" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void DuplicateAttemptLimitInPolicyIsAnError()
    {
        const string source = """
            module acme.demo
            application Demo {
              policy strict {
                attempts max 2
                attempts max 3
              }
            }
            """;

        var diagnostics = Compile(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3055" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void AttemptLimitLargerThanAnIntIsAnError()
    {
        const string source = """
            module acme.demo
            application Demo {
              attempts max 4294967297
            }
            """;

        var diagnostics = Compile(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3054" && d.Message.Contains("4294967297", StringComparison.Ordinal));
        var app = Assert.Single(Parser.Parse(source, new DiagnosticBag()).Declarations.OfType<ApplicationDecl>());
        Assert.NotEqual(1, app.AttemptsLimit?.MaxAttempts);
    }

    [Fact]
    public void APackageWithoutTheAttemptLimitFieldsStillOpens()
    {
        const string source = """
            module acme.demo
            capability Draft(topic: Text) -> Text { effects none }
            agent Writer { role "Write." provides Draft }
            application Demo {
              input topic: Text
              policy keep { deny delegate }
              objective main achievement { work write = Draft(topic) by Writer }
            }
            """;

        var json = CanonicalJson.Serialize(Lower(source));
        Assert.DoesNotContain("MaxModelCallAttempts", json, StringComparison.Ordinal);

        var read = CsmReader.Read(json);
        var app = Assert.Single(read.Nodes.OfType<ApplicationVersionCsm>());
        Assert.Null(app.MaxModelCallAttempts);
        Assert.Null(Assert.Single(app.Policies).MaxModelCallAttempts);
        Assert.Equal(json, CanonicalJson.Serialize(read));
    }

    private static DiagnosticBag Compile(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        new Checker(module, diagnostics).Check();
        return diagnostics;
    }

    private static CompiledModule Lower(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Diagnostics.Select(d => d.Message)));
        return Lowering.Lower(module, checker.Binder);
    }
}
