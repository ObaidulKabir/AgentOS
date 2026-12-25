using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>AOL workspace and command declarations, compiler checks and lowering (ADR-0058, decisions 4 and 12–16; AOS-W-SANDBOX-DECLARE-AND-ADMIT).</summary>
public class SandboxDeclarationTests
{
    private static (ModuleFile Module, Checker Checker, DiagnosticBag Diagnostics) Check(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        return (module, checker, diagnostics);
    }

    [Fact]
    public void ValidGitAndFolderWorkspacesAndCommandsParseCheckLowerAndRoundTrip()
    {
        const string source = """
            module sandbox_demo

            workspace Repo {
              source git "https://github.com/acme/shop" at commit "0123456789abcdef0123456789abcdef01234567"
              image "mcr.microsoft.com/dotnet/sdk@sha256:abcdef0123456789"
              limits { memory 4 GB, disk 10 GB, files 50000 }
            }

            workspace LocalCopy {
              source folder "./sample-repo"
              limits { disk 2 GB, files 5000 }
            }

            command Test in Repo {
              run ["dotnet", "test", "--no-restore", "--filter", filter]
              parameter filter: Text matching "^[A-Za-z0-9_.=&|]{0,200}$"
              hosts ["api.nuget.org"]
              timeout 10 minutes
              limits { cpu 2, memory 4 GB, output 64 KB }
            }

            agent Coder {
              role "Runs tests in Repo"
              autonomy {
                allow read Repo
                allow write Repo
                allow run Test
                require approval for write Repo by role reviewer
              }
            }
            """;

        var (module, checker, diagnostics) = Check(source);
        Assert.Empty(diagnostics.Diagnostics);

        var lowered = Lowering.Lower(module, checker.Binder);
        var repo = Assert.Single(lowered.Nodes.OfType<WorkspaceCsm>(), w => w.Name == "Repo");
        Assert.Equal("Git", repo.SourceKind);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", repo.SourceCommit);
        Assert.Equal(50000, repo.FileCountLimit);

        var local = Assert.Single(lowered.Nodes.OfType<WorkspaceCsm>(), w => w.Name == "LocalCopy");
        Assert.Equal("Folder", local.SourceKind);
        Assert.Equal("./sample-repo", local.SourceLocation);

        var cmd = Assert.Single(lowered.Nodes.OfType<CommandCsm>());
        Assert.Equal("Test", cmd.Name);
        Assert.Equal("Repo", cmd.WorkspaceName);
        Assert.Equal(["dotnet", "test", "--no-restore", "--filter", "filter"], cmd.Arguments);
        Assert.Equal(["api.nuget.org"], cmd.Hosts);
        var param = Assert.Single(cmd.Parameters);
        Assert.Equal("filter", param.Name);
        Assert.Equal("Text", param.Type);
        Assert.Equal("^[A-Za-z0-9_.=&|]{0,200}$", param.Pattern);

        // Formatting round-trip produces identical canonical CSM.
        var printed = ModulePrinter.Print(module);
        var (_, reparsedChecker, reparsedDiag) = Check(printed);
        Assert.Empty(reparsedDiag.Diagnostics);
        Assert.Equal(
            CanonicalJson.Serialize(lowered),
            CanonicalJson.Serialize(Lowering.Lower(reparsedChecker.Binder.Module, reparsedChecker.Binder)));
    }

    [Fact]
    public void CommandReferencingUnknownWorkspaceIsRefused()
    {
        const string source = """
            module m
            command Test in MissingRepo {
              run ["dotnet", "test"]
            }
            """;

        var (_, _, diagnostics) = Check(source);
        var error = Assert.Single(diagnostics.Diagnostics, d => d.Code == "AOL3034");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("MissingRepo", error.Message);
    }

    [Theory]
    [InlineData("""run "dotnet test" """)]
    [InlineData("run []")]
    [InlineData("""run ["dotnet", undeclaredParam]""")]
    public void CommandRunThatIsNotAValidListIsRefused(string runClause)
    {
        var source = $$"""
            module m
            workspace Repo { source folder "./repo" }
            command Test in Repo {
              {{runClause}}
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3035" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ParameterWithoutTypeIsRefused()
    {
        const string source = """
            module m
            workspace Repo { source folder "./repo" }
            command Test in Repo {
              run ["dotnet", "test", "--filter", filter]
              parameter filter matching "^[a-z]+$"
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3036" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ParameterWithoutPatternIsRefused()
    {
        const string source = """
            module m
            workspace Repo { source folder "./repo" }
            command Test in Repo {
              run ["dotnet", "test", "--filter", filter]
              parameter filter: Text
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3037" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ParameterWithInvalidRegexIsRefused()
    {
        const string source = """
            module m
            workspace Repo { source folder "./repo" }
            command Test in Repo {
              run ["dotnet", "test", "--filter", filter]
              parameter filter: Text matching "[unclosed"
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3038" && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("workspace Repo { source folder \"./r\"\n limits { disk 51 GB } }")]
    [InlineData("workspace Repo { source folder \"./r\"\n limits { memory 64 GB } }")]
    [InlineData("workspace Repo { source folder \"./r\"\n limits { files 500000 } }")]
    public void WorkspaceLimitsPastPlatformMaximumsAreRefused(string workspaceDecl)
    {
        var source = "module m\n" + workspaceDecl;
        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3040" && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("timeout 2 hours")]
    [InlineData("limits { cpu 32 }")]
    [InlineData("limits { memory 64 GB }")]
    [InlineData("limits { output 20 MB }")]
    public void CommandLimitsPastPlatformMaximumsAreRefused(string limitClause)
    {
        var source = $$"""
            module m
            workspace Repo { source folder "./r" }
            command Test in Repo {
              run ["dotnet", "test"]
              {{limitClause}}
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3040" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void GitWorkspaceWithoutPinnedCommitShaIsRefused()
    {
        const string source = """
            module m
            workspace Repo {
              source git "https://github.com/acme/shop" at commit "main"
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL3042" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void FreeShellCommandIsAllowedWithWarning()
    {
        const string source = """
            module m
            workspace Repo { source folder "./r" }
            command Shell in Repo {
              run ["bash", "-c", script]
              parameter script: Text matching "^[A-Za-z0-9 _.-]{1,100}$"
            }
            """;

        var (_, _, diagnostics) = Check(source);
        Assert.False(diagnostics.HasErrors);
        var warning = Assert.Single(diagnostics.Diagnostics, d => d.Code == "AOL3043");
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("free shell", warning.Message);
    }
}
