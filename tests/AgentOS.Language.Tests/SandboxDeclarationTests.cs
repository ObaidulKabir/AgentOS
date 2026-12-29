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
              image "mcr.microsoft.com/dotnet/sdk@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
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
        Assert.Equal(
            [new("dotnet", false), new("test", false), new("--no-restore", false), new("--filter", false), new CsmCommandArgument("filter", true)],
            cmd.Arguments);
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

    private static string WithCommand(string run, string rest = "") => $$"""
        module m
        workspace Repo { source folder "./r" }
        command Test in Repo {
          run {{run}}
          parameter filter: Text matching "^[a-z]+$"
          {{rest}}
        }
        """;

    [Fact]
    public void AParameterAndFixedTextOfTheSameNameCompileDifferently()
    {
        CommandCsm Compiled(string run)
        {
            var (module, checker, diagnostics) = Check(WithCommand(run));
            Assert.Empty(diagnostics.Diagnostics);
            return Assert.Single(Lowering.Lower(module, checker.Binder).Nodes.OfType<CommandCsm>());
        }

        Assert.Equal(new CsmCommandArgument("filter", true), Compiled("""["dotnet", filter]""").Arguments[1]);
        Assert.Equal(new CsmCommandArgument("filter", false), Compiled("""["dotnet", "filter"]""").Arguments[1]);
    }

    [Theory]
    [InlineData("ubuntu:latest")]
    [InlineData("ubuntu@sha256:0123456789abcdef")]
    [InlineData("")]
    public void AnImageThatIsNotPinnedByDigestIsRefused(string image)
    {
        var (_, _, diagnostics) = Check($$"""
            module m
            workspace Repo { source folder "./r"
              image "{{image}}" }
            """);
        Assert.Equal("AOL3045", Assert.Single(diagnostics.Diagnostics).Code);
    }

    [Theory]
    [InlineData("deny run Tset")]
    [InlineData("allow run Repo")]
    [InlineData("require approval for run Tset by role reviewer within 30m")]
    [InlineData("deny write Rebo")]
    [InlineData("allow read Test")]
    public void ARuleThatNamesNothingDeclaredIsRefusedWhereverItIsWritten(string rule)
    {
        foreach (var owner in new[]
        {
            $"agent Coder {{ autonomy {{ {rule} }} }}",
            $"agent Coder {{ profile fast {{ autonomy {{ {rule} }} }} }}",
            $"trait Careful {{ autonomy {{ {rule} }} }}",
            $"application App {{ policy Safe {{ {rule} }} }}",
        })
        {
            var (_, _, diagnostics) = Check(WithCommand("""["dotnet", filter]""") + "\n" + owner);
            Assert.Equal("AOL3046", Assert.Single(diagnostics.Diagnostics).Code);
        }
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.nuget.org")]
    [InlineData("169.254.169.254")]
    [InlineData("0xa9.0xfe.0xa9.0xfe")]
    [InlineData("2852039166")]
    [InlineData("[::1]")]
    [InlineData("localhost")]
    [InlineData("api.nuget.org:443")]
    [InlineData("https://api.nuget.org")]
    [InlineData("api.nuget.org/v3")]
    [InlineData("api..org")]
    public void AHostThatIsNotAnExactNameIsRefused(string host)
    {
        var (_, _, diagnostics) = Check(WithCommand("""["dotnet", filter]""", $"hosts [\"{host}\"]"));
        Assert.Equal("AOL3044", Assert.Single(diagnostics.Diagnostics).Code);
    }

    [Theory]
    [InlineData("api.nuget.org")]
    [InlineData("mirror-1.corp.internal")]
    [InlineData("xn--bcher-kva.example")]
    public void AnExactHostNameIsAccepted(string host)
    {
        var (_, _, diagnostics) = Check(WithCommand("""["dotnet", filter]""", $"hosts [\"{host}\"]"));
        Assert.Empty(diagnostics.Diagnostics);
    }

    [Theory]
    [InlineData("9000000000000000000 GB", "AOL3040")]
    [InlineData("79228162514264337593543950335 GB", "AOL1004")]
    [InlineData("9999999999999b", "AOL1004")]
    [InlineData("99999999999999999999999999999999.5 GB", "AOL1004")]
    public void AHugeLimitIsAnErrorAndNotACrash(string size, string code)
    {
        var (_, _, diagnostics) = Check($$"""
            module m
            workspace Repo { source folder "./r"
              limits { disk {{size}} } }
            """);
        Assert.Equal(code, diagnostics.Diagnostics[0].Code);
        Assert.True(diagnostics.HasErrors);
    }

    [Theory]
    [InlineData("bash.exe")]
    [InlineData("C:/Windows/System32/PowerShell.EXE")]
    [InlineData("/bin/sh")]
    [InlineData("busybox")]
    public void AShellIsWarnedAboutUnderAnyFileName(string program)
    {
        var (_, _, diagnostics) = Check(WithCommand($"[\"{program}\", \"-c\", filter]"));
        Assert.Equal("AOL3043", Assert.Single(diagnostics.Diagnostics).Code);
    }
}
