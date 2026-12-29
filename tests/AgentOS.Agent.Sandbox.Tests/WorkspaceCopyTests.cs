using System.Diagnostics;
using System.Formats.Tar;
using AgentOS.Gateways.Sandbox;

namespace AgentOS.Agent.Sandbox.Tests;

/// <summary>What a workspace copy takes and leaves out (ADR-0058, decisions 2 and 16).</summary>
public sealed class WorkspaceCopyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aos-copy-test-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_folder, recursive: true);
    }

    private void Put(string path, string text = "x")
    {
        var full = Path.Combine(_folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private SandboxWorkspace Folder(string? sub = null, long bytes = 1 << 30, long files = 1000) =>
        new("Repo", WorkspaceSourceKind.Folder, sub is null ? _folder : Path.Combine(_folder, sub), null, null, 1 << 30, bytes, files);

    private static async Task<(Dictionary<string, TarEntry> Entries, CopyReport Report)> CopyAsync(SandboxWorkspace workspace, WorkspaceCopy? copy = null)
    {
        var stream = new MemoryStream();
        var report = await (copy ?? new WorkspaceCopy()).WriteAsync(workspace, stream, CancellationToken.None);
        stream.Position = 0;
        var entries = new Dictionary<string, TarEntry>();
        await using var reader = new TarReader(stream);
        while (await reader.GetNextEntryAsync(copyData: true) is { } entry)
        {
            entries.Add(entry.Name, entry);
        }

        return (entries, report);
    }

    private static string TextOf(TarEntry entry) => new StreamReader(entry.DataStream ?? Stream.Null).ReadToEnd();

    [Fact]
    public async Task FilesThatMayHoldSecretsAreLeftOutAndNamed()
    {
        string[] secret =
        [
            ".env", ".env.local", "app/.ENV", "certs/site.pem", "certs/site.PFX", "deploy.key", "id_rsa", "keys/id_ed25519", ".npmrc", "web/.npmrc",
            ".git-credentials", ".netrc", ".aws/config", "home/.ssh/config", "nuget.config",
        ];
        foreach (var path in secret)
        {
            Put(path, "<packageSourceCredentials><a><add key=\"ClearTextPassword\" value=\"hunter2\" /></a></packageSourceCredentials>");
        }

        Put("src/Program.cs", "code");
        Put("src/NuGet.config", "<configuration><packageSources /></configuration>");
        Put("environment.md");
        Put("src/keyboard.cs");
        var (entries, report) = await CopyAsync(Folder());

        Assert.Equal(["environment.md", "src/NuGet.config", "src/Program.cs", "src/keyboard.cs"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(secret.Order(StringComparer.Ordinal), report.Denied.Order(StringComparer.Ordinal));
        Assert.Equal("code", TextOf(entries["src/Program.cs"]));
        Assert.Equal(4, report.Files);
    }

    [Fact]
    public async Task ANamedExceptionIsCopiedAndNothingElseWithThatName()
    {
        Put(".env.example", "PORT=1");
        Put("sub/.env.example", "PORT=2");
        var (entries, report) = await CopyAsync(Folder(), new WorkspaceCopy([".env.example"]));
        Assert.Equal([".env.example"], entries.Keys);
        Assert.Equal(["sub/.env.example"], report.Denied);
    }

    [Fact]
    public async Task WhatGitignoreIgnoresIsLeftOutInANewFolderAndInARepository()
    {
        Put(".gitignore", "bin/\n*.log\n!keep.log\n");
        Put("bin/app.dll");
        Put("a.log");
        Put("keep.log");
        Put("sub/.gitignore", "local.json\n");
        Put("sub/local.json");
        Put("sub/shared.json");
        string[] expected = [".gitignore", "keep.log", "sub/.gitignore", "sub/shared.json"];
        Assert.Equal(expected, (await CopyAsync(Folder())).Entries.Keys.Order(StringComparer.Ordinal));

        Git("init", "--quiet");
        Assert.Equal(expected, (await CopyAsync(Folder())).Entries.Keys.Order(StringComparer.Ordinal));

        // The rules above a folder hold for it too.
        Put("sub/bin/x.dll");
        Assert.Equal([".gitignore", "shared.json"], (await CopyAsync(Folder("sub"))).Entries.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheFoldersOwnGitConfigurationStartsNoProgram()
    {
        Git("init", "--quiet");
        var marker = Path.Combine(_folder, "ran").Replace('\\', '/');
        File.AppendAllText(Path.Combine(_folder, ".git", "config"), $"\n[core]\n\tfsmonitor = \"touch '{marker}'; false\"\n");
        Put("a.txt");
        var (entries, _) = await CopyAsync(Folder());
        Assert.Equal(["a.txt"], entries.Keys);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ALinkIsNotFollowedOutOfTheFolder()
    {
        Put("inside/a.txt");
        Put("outside/secret.txt", "secret");
        var link = Path.Combine(_folder, "inside", "way-out");
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no special right, unlike a symbolic link.
            using var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, Path.Combine(_folder, "outside")]) { RedirectStandardOutput = true })!;
            await made.WaitForExitAsync();
            Assert.Equal(0, made.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, Path.Combine(_folder, "outside"));
        }

        try
        {
            var (entries, report) = await CopyAsync(Folder("inside"));
            Assert.Equal(["a.txt"], entries.Keys);
            Assert.Equal(1, report.LinksSkipped);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task ACopyOverItsLimitsIsRefused()
    {
        Put("a.txt", new string('x', 600));
        Put("b.txt", new string('x', 600));
        await Assert.ThrowsAsync<SandboxException>(() => CopyAsync(Folder(bytes: 1000)));
        await Assert.ThrowsAsync<SandboxException>(() => CopyAsync(Folder(files: 1)));
    }

    [Fact]
    public async Task AGitWorkspaceIsThePinnedCommitWithoutSecrets()
    {
        Git("init", "--quiet");
        Put("a.txt", "first");
        Put("hidden.txt", "kept");
        Put(".gitattributes", "hidden.txt export-ignore\n");
        Put("server.key", "secret");
        Git("add", "--all");
        Git("-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "--quiet", "-m", "one");
        var commit = Git("rev-parse", "HEAD").Trim();
        Git("config", "uploadpack.allowAnySHA1InWant", "true");
        Put("a.txt", "second");
        Git("-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "--quiet", "-am", "two");

        var workspace = new SandboxWorkspace("Repo", WorkspaceSourceKind.Git, _folder, commit, null, 1 << 30, 1 << 30, 100);
        var (entries, report) = await CopyAsync(workspace, new WorkspaceCopy(allowLocalGit: true));
        Assert.Equal([".gitattributes", "a.txt", "hidden.txt"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("first", TextOf(entries["a.txt"]));
        Assert.Equal(["server.key"], report.Denied);
    }

    [Theory]
    [InlineData("http://example.com/r.git")]
    [InlineData("ext::sh -c whoami")]
    [InlineData("file:///c:/repo")]
    [InlineData("https://name:secret@example.com/r.git")]
    [InlineData("--upload-pack=touch x")]
    public void OnlyAnHttpsRepositoryWithoutASecretIsFetched(string address) =>
        Assert.Throws<SandboxException>(() => new WorkspaceCopy().Check(new SandboxWorkspace("Repo", WorkspaceSourceKind.Git, address, new string('a', 40), null, 1, 1, 1)));

    [Fact]
    public void AShortenedCommitIsRefused() =>
        Assert.Throws<SandboxException>(() => new WorkspaceCopy().Check(new SandboxWorkspace("Repo", WorkspaceSourceKind.Git, "https://example.com/r.git", "abcdef1", null, 1, 1, 1)));

    private string Git(params string[] arguments)
    {
        using var git = Process.Start(new ProcessStartInfo("git", arguments) { WorkingDirectory = _folder, RedirectStandardOutput = true })!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);
        return output;
    }
}
