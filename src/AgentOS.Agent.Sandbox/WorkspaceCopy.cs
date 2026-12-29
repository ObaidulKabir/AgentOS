using System.ComponentModel;
using System.Formats.Tar;
using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;
using AgentOS.Gateways.Sandbox;

namespace AgentOS.Agent.Sandbox;

/// <summary>What a workspace copy took, and the paths it left out because they may hold secrets.</summary>
internal sealed record CopyReport(int Files, long Bytes, IReadOnlyList<string> Denied, int LinksSkipped);

/// <summary>
/// Writes a workspace's first content as a tar stream (ADR-0058, decisions 2 and 16). It leaves out what <c>.gitignore</c> ignores, git's
/// own folder, and files that usually hold secrets. It reads the source and never changes it, and never follows a link out of it.
/// </summary>
internal sealed partial class WorkspaceCopy
{
    private static readonly string[] DeniedFiles =
    [
        ".env*", "*.pem", "*.pfx", "*.p12", "*.key", "*.jks", "*.keystore", "id_*", ".npmrc", ".pypirc", ".netrc", "_netrc", ".git-credentials", "credentials", "credentials.json",
    ];

    private static readonly string[] DeniedFolders = [".env*", ".ssh", ".aws", ".azure", ".gnupg", ".kube", ".git"];

    private static readonly TimeSpan ListTime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FetchTime = TimeSpan.FromMinutes(10);

    private readonly HashSet<string> _keep;
    private readonly bool _allowLocalGit;

    /// <param name="keep">Paths, relative to the workspace, that are copied although their name is on the deny list.</param>
    /// <param name="allowLocalGit">Test seam: lets a git source name a repository on this machine.</param>
    public WorkspaceCopy(IEnumerable<string>? keep = null, bool allowLocalGit = false)
    {
        _keep = (keep ?? []).Select(path => path.Replace('\\', '/').TrimStart('/')).ToHashSet(StringComparer.Ordinal);
        _allowLocalGit = allowLocalGit;
    }

    public Task<CopyReport> WriteAsync(SandboxWorkspace workspace, Stream tar, CancellationToken cancellationToken) =>
        workspace.Source == WorkspaceSourceKind.Git ? WriteGitAsync(workspace, tar, cancellationToken) : WriteFolderAsync(workspace, tar, cancellationToken);

    /// <summary>Refuses a source that can never be copied, before anything is created for it.</summary>
    public void Check(SandboxWorkspace workspace)
    {
        if (workspace.Source == WorkspaceSourceKind.Folder)
        {
            if (!Directory.Exists(workspace.Location))
            {
                throw new SandboxException($"Workspace '{workspace.Name}' copies the folder '{workspace.Location}', which does not exist.");
            }

            return;
        }

        if (!FullCommit().IsMatch(workspace.Commit ?? ""))
        {
            throw new SandboxException($"Workspace '{workspace.Name}' must name its commit in full (40 or 64 characters), because a shortened one can come to mean another commit.");
        }

        if (!_allowLocalGit && !(Uri.TryCreate(workspace.Location, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0))
        {
            throw new SandboxException($"Workspace '{workspace.Name}' must fetch its repository over https, with no name or password in the address.");
        }
    }

    /// <summary>True when a path's name says it may hold a secret and the deployment did not name it as an exception.</summary>
    public bool IsDenied(string path)
    {
        if (_keep.Contains(path))
        {
            return false;
        }

        var parts = path.Split('/');
        return DeniedFiles.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, parts[^1], ignoreCase: true))
            || parts[..^1].Any(part => DeniedFolders.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, part, ignoreCase: true)));
    }

    /// <summary>A NuGet configuration is copied unless it holds a password or a key.</summary>
    private static bool HoldsNuGetSecret(string path, string text) =>
        Path.GetFileName(path).Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
        && (text.Contains("packageSourceCredentials", StringComparison.OrdinalIgnoreCase) || text.Contains("<apikeys", StringComparison.OrdinalIgnoreCase));

    private async Task<CopyReport> WriteFolderAsync(SandboxWorkspace workspace, Stream tar, CancellationToken cancellationToken)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.Location));
        var count = new Counter(workspace);
        await using var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true);
        var links = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var path in await ListFolderAsync(folder, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDenied(path))
            {
                count.Denied.Add(path);
                continue;
            }

            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            if (IsReachedByLink(folder, path, links) || !File.Exists(full))
            {
                count.Links++;
                continue;
            }

            await using var content = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
            if (Path.GetFileName(path).Equals("nuget.config", StringComparison.OrdinalIgnoreCase) && !_keep.Contains(path))
            {
                using var reader = new StreamReader(content, leaveOpen: true);
                if (HoldsNuGetSecret(path, await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)))
                {
                    count.Denied.Add(path);
                    continue;
                }

                content.Position = 0;
            }

            count.Add(content.Length);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, path)
            {
                Mode = await ModeOfAsync(full, content, cancellationToken).ConfigureAwait(false),
                ModificationTime = File.GetLastWriteTimeUtc(full),
                DataStream = content,
            };
            await writer.WriteEntryAsync(entry, cancellationToken).ConfigureAwait(false);
        }

        return count.Report();
    }

    /// <summary>Windows keeps no "may be run" mark, so there a file that starts with <c>#!</c> gets one.</summary>
    private static async Task<UnixFileMode> ModeOfAsync(string file, FileStream content, CancellationToken cancellationToken)
    {
        const UnixFileMode plain = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode runnable = plain | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        if (!OperatingSystem.IsWindows())
        {
            return (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0 ? runnable : plain;
        }

        var start = new byte[2];
        var read = await content.ReadAtLeastAsync(start, 2, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        content.Position = 0;
        return read == 2 && start[0] == '#' && start[1] == '!' ? runnable : plain;
    }

    /// <summary>True when a file, or a folder on the way to it, is a link: following it could copy something from outside the folder.</summary>
    private static bool IsReachedByLink(string folder, string path, Dictionary<string, bool> known)
    {
        var at = 0;
        while (at >= 0)
        {
            at = path.IndexOf('/', at);
            var part = at < 0 ? path : path[..at];
            if (!known.TryGetValue(part, out var isLink))
            {
                try
                {
                    isLink = (File.GetAttributes(Path.Combine(folder, part)) & FileAttributes.ReparsePoint) != 0;
                }
                catch (IOException)
                {
                    isLink = true;
                }

                if (at >= 0)
                {
                    known[part] = isLink;
                }
            }

            if (isLink)
            {
                return true;
            }

            if (at >= 0)
            {
                at++;
            }
        }

        return false;
    }

    /// <summary>
    /// The folder's files that <c>.gitignore</c> does not ignore, as git itself reads it. Git is run against an empty repository of our own,
    /// because the folder's own git configuration could name a program for git to start.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ListFolderAsync(string folder, CancellationToken cancellationToken)
    {
        // A folder inside a repository is also ruled by the .gitignore files above it.
        var top = new DirectoryInfo(folder);
        while (top is not null && !Path.Exists(Path.Combine(top.FullName, ".git")))
        {
            top = top.Parent;
        }

        var root = top?.FullName ?? folder;
        var prefix = Path.GetRelativePath(root, folder).Replace('\\', '/');
        prefix = prefix == "." ? "" : prefix + "/";
        var empty = Directory.CreateTempSubdirectory("aos-git-");
        try
        {
            await GitAsync(["init", "--quiet", empty.FullName], empty.FullName, ListTime, cancellationToken).ConfigureAwait(false);
            List<string> arguments = ["--git-dir", Path.Combine(empty.FullName, ".git"), "--work-tree", root, "-c", "core.longpaths=true", "ls-files", "-z", "--others", "--exclude-standard"];
            var excludes = Path.Combine(root, ".git", "info", "exclude");
            if (File.Exists(excludes))
            {
                arguments.Add("--exclude-from=" + excludes);
            }

            arguments.AddRange(["--", prefix.Length == 0 ? "." : ":(literal)" + prefix]);
            var listed = await GitAsync(arguments, root, ListTime, cancellationToken).ConfigureAwait(false);
            return listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(path => path.StartsWith(prefix, StringComparison.Ordinal))
                .Select(path => path[prefix.Length..])
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        finally
        {
            DeleteFolder(empty);
        }
    }

    private async Task<CopyReport> WriteGitAsync(SandboxWorkspace workspace, Stream tar, CancellationToken cancellationToken)
    {
        var repository = Directory.CreateTempSubdirectory("aos-git-");
        try
        {
            var gitDir = Path.Combine(repository.FullName, ".git");
            await GitAsync(["init", "--quiet", repository.FullName], repository.FullName, ListTime, cancellationToken).ConfigureAwait(false);
            await GitAsync(["--git-dir", gitDir, "fetch", "--quiet", "--depth", "1", "--no-tags", "--", workspace.Location, workspace.Commit!],
                repository.FullName, FetchTime, cancellationToken, protocol: _allowLocalGit ? "file" : "https").ConfigureAwait(false);
            var fetched = await GitAsync(["--git-dir", gitDir, "rev-parse", "--verify", "FETCH_HEAD^{commit}"], repository.FullName, ListTime, cancellationToken).ConfigureAwait(false);
            if (!fetched.Output.Trim().Equals(workspace.Commit, StringComparison.OrdinalIgnoreCase))
            {
                throw new SandboxException($"Workspace '{workspace.Name}': the repository gave another commit than the one it is pinned to.");
            }

            // This file outranks the repository's own .gitattributes, which could otherwise hide or change files in the copy.
            Directory.CreateDirectory(Path.Combine(gitDir, "info"));
            await File.WriteAllTextAsync(Path.Combine(gitDir, "info", "attributes"), "* -export-ignore -export-subst -text -eol -ident -filter\n", cancellationToken).ConfigureAwait(false);
            var count = new Counter(workspace);
            await using var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true);
            await GitAsync(["--git-dir", gitDir, "-c", "core.autocrlf=false", "archive", "--format=tar", "FETCH_HEAD"], repository.FullName, FetchTime, cancellationToken,
                async (archive, token) =>
                {
                    await using var reader = new TarReader(archive, leaveOpen: true);
                    while (await reader.GetNextEntryAsync(copyData: false, token).ConfigureAwait(false) is { } entry)
                    {
                        await CopyEntryAsync(entry, writer, count, token).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
            return count.Report();
        }
        finally
        {
            DeleteFolder(repository);
        }
    }

    private async Task CopyEntryAsync(TarEntry entry, TarWriter writer, Counter count, CancellationToken cancellationToken)
    {
        if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.SymbolicLink))
        {
            return;
        }

        if (IsDenied(entry.Name))
        {
            count.Denied.Add(entry.Name);
            return;
        }

        if (entry.EntryType == TarEntryType.SymbolicLink)
        {
            // Kept as a link: nothing on the host follows it, and inside the container it can only reach the container.
            count.Add(0);
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, entry.Name) { LinkName = entry.LinkName }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var data = entry.DataStream ?? Stream.Null;
        if (Path.GetFileName(entry.Name).Equals("nuget.config", StringComparison.OrdinalIgnoreCase) && !_keep.Contains(entry.Name))
        {
            var held = new MemoryStream();
            await data.CopyToAsync(held, cancellationToken).ConfigureAwait(false);
            if (HoldsNuGetSecret(entry.Name, Encoding.UTF8.GetString(held.ToArray())))
            {
                count.Denied.Add(entry.Name);
                return;
            }

            held.Position = 0;
            data = held;
        }

        count.Add(entry.Length);
        await writer.WriteEntryAsync(
            new PaxTarEntry(TarEntryType.RegularFile, entry.Name) { Mode = entry.Mode, ModificationTime = entry.ModificationTime, DataStream = data }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs git with nobody's configuration, credentials, hooks or prompts: only what is named here.</summary>
    private static async Task<HostResult> GitAsync(
        IReadOnlyList<string> arguments, string folder, TimeSpan timeout, CancellationToken cancellationToken,
        Func<Stream, CancellationToken, Task>? readOutput = null, string protocol = "https")
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Environment.GetEnvironmentVariables().Keys.OfType<string>().Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)))
        {
            environment[name] = null;
        }

        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_ALLOW_PROTOCOL"] = protocol;
        HostResult result;
        try
        {
            result = await HostProcess.RunAsync("git", arguments, timeout, folder, environment, readOutput: readOutput, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new SandboxException("Making a workspace needs git on this machine, and it was not found.", ex);
        }
        catch (TimeoutException ex)
        {
            throw new SandboxException("Making the workspace took too long: " + ex.Message, ex);
        }

        return result.Ok ? result : throw new SandboxException("Making the workspace failed: git said: " + result.Why);
    }

    private static void DeleteFolder(DirectoryInfo folder)
    {
        try
        {
            // Git marks its object files read-only, and Windows will not delete those.
            foreach (var file in folder.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.Attributes = FileAttributes.Normal;
            }

            folder.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the system's own cleaning of temporary files; it holds no secret of the user's.
        }
    }

    [GeneratedRegex(@"\A(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex FullCommit();

    /// <summary>Counts what is copied and stops at the workspace's limits, before the copy fills a disk.</summary>
    private sealed class Counter(SandboxWorkspace workspace)
    {
        private int _files;
        private long _bytes;

        public List<string> Denied { get; } = [];

        public int Links { get; set; }

        public void Add(long bytes)
        {
            _files++;
            _bytes += bytes;
            if (_files > workspace.MaxFiles)
            {
                throw new SandboxException($"Workspace '{workspace.Name}' has more than its limit of {workspace.MaxFiles} files.");
            }

            if (_bytes > workspace.DiskBytes)
            {
                throw new SandboxException($"Workspace '{workspace.Name}' is larger than its disk limit of {workspace.DiskBytes / (1024 * 1024)} MB.");
            }
        }

        public CopyReport Report() => new(_files, _bytes, Denied, Links);
    }
}
