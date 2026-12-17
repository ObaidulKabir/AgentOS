using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AgentOS.Compiler.Packaging;
using AgentOS.Language.Ast;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Compiler.Tests;

/// <summary>An .aopkg is a deterministic archive whose lock pins every entry, and a host refuses one that changed (ADR-0045).</summary>
public class ApplicationPackageTests
{
    private const string SourceEntry = "sources/acme.research.brief.aol";

    [Fact]
    public void BuildingMarketBriefPinsEveryEntryItsCompilerAndItsImports()
    {
        var built = Build(MarketBrief());

        var entries = Entries(built.Bytes);
        Assert.Equal(["csm.json", "package.json", "package.lock", SourceEntry], entries.Keys.Order(StringComparer.Ordinal));
        using var lockFile = JsonDocument.Parse(entries["package.lock"]);
        var root = lockFile.RootElement;
        Assert.Equal("aopkg/1", root.GetProperty("format").GetString());
        Assert.Equal(AolCompiler.Version, root.GetProperty("compiler").GetString());
        Assert.Equal("csm/1", root.GetProperty("csmSchema").GetString());
        var pinned = root.GetProperty("entries").EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString());
        Assert.Equal(["csm.json", "package.json", SourceEntry], pinned.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, hash) in pinned)
        {
            Assert.Equal(ApplicationPackage.Hash(entries[name]), hash);
        }

        Assert.Empty(root.GetProperty("dependencies").EnumerateObject());
        var import = Assert.Single(root.GetProperty("imports").EnumerateObject());
        Assert.Equal(("std.tools.web.Search", "environment"), (import.Name, import.Value.GetString()));
        Assert.Equal(ApplicationPackage.Hash(entries["package.lock"]), built.Identity);

        using var manifest = JsonDocument.Parse(entries["package.json"]);
        Assert.Equal("acme.research.brief", manifest.RootElement.GetProperty("name").GetString());
        Assert.Equal("0.0.0-dev", manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal(AolCompiler.Edition, manifest.RootElement.GetProperty("edition").GetString());
        Assert.Equal("MarketBrief", manifest.RootElement.GetProperty("entry").GetString());
        Assert.Equal(MarketBrief().Replace("\r\n", "\n", StringComparison.Ordinal), Encoding.UTF8.GetString(entries[SourceEntry]));
    }

    [Fact]
    public void TheSameSourcesBuildTheSameBytes()
    {
        var first = Build(MarketBrief());
        var second = Build(MarketBrief());
        var released = Build(MarketBrief(), "1.2.0");

        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal(first.Identity, second.Identity);
        Assert.NotEqual(first.Identity, released.Identity);
        Assert.Equal("1.2.0", released.Manifest.Version);
    }

    [Fact]
    public void ACheckoutsLineEndingsDoNotChangeThePackage()
    {
        var lf = MarketBrief().Replace("\r\n", "\n", StringComparison.Ordinal);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        Assert.Equal(Build(lf).Bytes, Build(crlf).Bytes);
    }

    [Fact]
    public void OpeningAPackageReadsTheApplicationFromItsCsm()
    {
        var source = MarketBrief();
        var built = Build(source);

        var opened = Open(built.Bytes);

        Assert.Equal(CanonicalJson.Serialize(Compile(source).Compiled), CanonicalJson.Serialize(opened.Module));
        Assert.Equal(built.Manifest, opened.Manifest);
        Assert.Equal(built.Identity, opened.Identity);
    }

    [Fact]
    public void APackageRepackedByAnotherZipToolStillOpens()
    {
        var built = Build(MarketBrief());

        var opened = Open(Repack(built.Bytes, _ => { }));

        Assert.Equal(built.Identity, opened.Identity);
    }

    public static TheoryData<string, string> Alterations() => new()
    {
        { "csm", "entry 'csm.json' does not match the lock" },
        { "source", $"entry '{SourceEntry}' does not match the lock" },
        { "manifest", "entry 'package.json' does not match the lock" },
        { "extra", "entry 'notes.txt' is not named by the lock" },
        { "extension", "entry 'extensions/Acme.dll' is an extension" },
        { "missing", "entry 'csm.json', which the lock names, is missing" },
        { "schema", "pins the CSM schema 'csm/2'; this host reads csm/1" },
        { "dependency", "pins package dependencies" },
        { "unlocked", "it has no 'package.lock'" },
        { "rewritten", "entry 'csm.json' does not read as csm/1" },
    };

    [Theory]
    [MemberData(nameof(Alterations))]
    public void AnAlteredPackageIsRefusedWithTheEntryAndTheReason(string alteration, string reason)
    {
        var built = Build(MarketBrief());
        var altered = Repack(built.Bytes, entries => Alter(entries, alteration));

        var refused = Assert.Throws<PackageRefusedException>(() => Open(altered));

        Assert.Contains(reason, refused.Message);
    }

    [Fact]
    public void AByteChangedInsideTheArchiveIsRefused()
    {
        var bytes = Build(MarketBrief()).Bytes;
        var at = IndexOf(bytes, Encoding.UTF8.GetBytes("Researcher"));
        bytes[at] = (byte)'r';

        Assert.Throws<PackageRefusedException>(() => Open(bytes));
    }

    [Fact]
    public void AFileThatIsNotAnArchiveIsRefused()
    {
        var refused = Assert.Throws<PackageRefusedException>(() => Open(Encoding.UTF8.GetBytes(MarketBrief())));

        Assert.Contains("it is not a ZIP archive", refused.Message);
    }

    [Theory]
    [InlineData("1.2", "is not a semantic version")]
    [InlineData("v1.2.0", "is not a semantic version")]
    [InlineData("01.2.0", "is not a semantic version")]
    public void AVersionThatIsNotSemanticIsRefused(string version, string reason)
    {
        var refused = Assert.Throws<PackageBuildException>(() => Build(MarketBrief(), version));

        Assert.Contains(reason, refused.Message);
    }

    [Fact]
    public void AModuleWithoutAnApplicationIsNotPackaged()
    {
        var refused = Assert.Throws<PackageBuildException>(() => Build("module m\ntype X {\n  a: Int\n}\n"));

        Assert.Contains("declares no application", refused.Message);
    }

    private static void Alter(SortedDictionary<string, byte[]> entries, string alteration)
    {
        switch (alteration)
        {
            case "csm":
                entries["csm.json"] = Replace(entries["csm.json"], "Researcher", "Researchor");
                break;
            case "source":
                entries[SourceEntry] = Replace(entries[SourceEntry], "allow spend <= 2 USD", "allow spend <= 200 USD");
                break;
            case "manifest":
                entries["package.json"] = Replace(entries["package.json"], "0.0.0-dev", "9.9.9");
                break;
            case "extra":
                entries["notes.txt"] = Encoding.UTF8.GetBytes("hello");
                break;
            case "extension":
                entries["extensions/Acme.dll"] = [0x4d, 0x5a];
                break;
            case "missing":
                entries.Remove("csm.json");
                break;
            case "schema":
                entries["package.lock"] = Replace(entries["package.lock"], "csm/1", "csm/2");
                break;
            case "dependency":
                entries["package.lock"] = Replace(entries["package.lock"], "\"dependencies\":{}", "\"dependencies\":{\"acme.quality\":\"2.3.0\"}");
                break;
            case "unlocked":
                entries.Remove("package.lock");
                break;
            case "rewritten":
                // A lock rewritten to match is not caught by hashes (ADR-0045), but the CSM must still read as csm/1.
                var csm = Replace(entries["csm.json"], "\"Kind\":\"enum\"", "\"Kind\":\"widget\"");
                entries["package.lock"] = Replace(
                    entries["package.lock"], ApplicationPackage.Hash(entries["csm.json"]), ApplicationPackage.Hash(csm));
                entries["csm.json"] = csm;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(alteration), alteration, null);
        }
    }

    private static BuiltPackage Build(string source, string version = "0.0.0-dev")
    {
        var (module, compiled) = Compile(source);
        return ApplicationPackage.Build(module, compiled, source, version);
    }

    private static ApplicationPackage Open(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return ApplicationPackage.Open(stream);
    }

    private static (ModuleFile Module, CompiledModule Compiled) Compile(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        Assert.False(diagnostics.HasErrors);
        return (module, Lowering.Lower(module, checker.Binder));
    }

    private static SortedDictionary<string, byte[]> Entries(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var content = entry.Open();
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            entries[entry.FullName] = buffer.ToArray();
        }

        return entries;
    }

    /// <summary>Rewrites the package with the framework's own ZIP writer, which compresses, after <paramref name="change"/>.</summary>
    private static byte[] Repack(byte[] bytes, Action<SortedDictionary<string, byte[]>> change)
    {
        var entries = Entries(bytes);
        change(entries);
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                stream.Write(content);
            }
        }

        return output.ToArray();
    }

    private static byte[] Replace(byte[] bytes, string from, string to)
    {
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains(from, text);
        return Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal));
    }

    private static int IndexOf(byte[] bytes, byte[] pattern)
    {
        for (var i = 0; i <= bytes.Length - pattern.Length; i++)
        {
            if (bytes.AsSpan(i, pattern.Length).SequenceEqual(pattern))
            {
                return i;
            }
        }

        throw new InvalidOperationException("pattern not found");
    }

    private static string MarketBrief()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "samples", "MarketBrief", "MarketBrief.aol"));
    }
}
