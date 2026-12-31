using System.ComponentModel;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Syntax;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentOS.Cli;

// An editor starts aos as a server. ADR-0040 still disallows AgentOS starting stdio servers
// as tools. This server has no execution, model, or gateway dependencies.
internal static class AolMcpCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter stderr, CancellationToken cancellationToken)
    {
        if (args.Length != 0)
        {
            stderr.WriteLine("aos: usage: aos mcp");
            return 2;
        }

        var files = new AolMcpFiles(Directory.GetCurrentDirectory());
        var docs = new AolMcpLibrary();
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "aos", Version = Cli.VersionString() },
            ToolCollection = new()
            {
                Tool("aol_list_sections", docs.ListSections),
                Tool("aol_read_section", docs.ReadSection),
                Tool("aol_search", docs.Search),
                Tool("aol_explain_error", docs.ExplainError),
                Tool("aol_list_samples", docs.ListSamples),
                Tool("aol_read_sample", docs.ReadSample),
                Tool("aol_check", Check),
                Tool("aol_format", Format),
                Tool("aol_test", Test),
            },
        };

        // The transport exclusively owns stdout; no host lifetime or console logger is registered.
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
        return 0;

        [Description("Parse and check AOL, returning the same diagnostics as aos check, and the work items whose answers are checked against a declared type.")]
        CheckReply Check(
            [Description("A file relative to the server's working directory; omit when passing text.")] string? path = null,
            [Description("Inline AOL source; omit when passing a path.")] string? text = null)
        {
            var (source, _) = files.Read(path, text);
            var (diagnostics, module, binder) = Cli.CheckSource(source);
            return new(!diagnostics.HasErrors, ToReply(diagnostics), Cli.CheckedWork(diagnostics, module, binder));
        }

        [Description("Format AOL as aos fmt does; only return text, never change the file.")]
        FormatReply Format(
            [Description("A file relative to the server's working directory; omit when passing text.")] string? path = null,
            [Description("Inline AOL source; omit when passing a path.")] string? text = null)
        {
            var (source, _) = files.Read(path, text);
            var (diagnostics, formatted) = Cli.FormatSource(source);
            var hasComments = new Lexer(source, new DiagnosticBag()).Tokenize().Any(t =>
                t.Kind is SyntaxKind.LineComment or SyntaxKind.DocComment or SyntaxKind.BlockComment);
            return new(formatted, ToReply(diagnostics), hasComments ? "Comments are not kept by aos fmt." : null);
        }

        [Description("Run AOL test declarations as aos test does, with fixtures confined to the server's working directory.")]
        TestReply Test(
            [Description("A file relative to the server's working directory; omit when passing text.")] string? path = null,
            [Description("Inline AOL source; fixtures are relative to the working directory.")] string? text = null)
        {
            var (source, directory) = files.Read(path, text);
            var (diagnostics, results) = Cli.TestSource(source, directory, fixture => files.ResolveFixture(directory, fixture));
            return new(!diagnostics.HasErrors && results.All(t => t.Passed), ToReply(diagnostics), results);
        }
    }

    private static McpServerTool Tool(string name, Delegate method) => McpServerTool.Create(method,
        new McpServerToolCreateOptions { Name = name, ReadOnly = true, OpenWorld = false, UseStructuredContent = true });

    private static DiagnosticReply[] ToReply(DiagnosticBag bag) =>
        bag.Diagnostics.Select(d =>
            new DiagnosticReply(d.Code, d.Severity.ToString().ToLowerInvariant(), d.Message, d.Span.Line, d.Span.Column)).ToArray();

    internal sealed record DiagnosticReply(string Code, string Severity, string Message, int Line, int Column);
    internal sealed record CheckReply(bool Passed, DiagnosticReply[] Diagnostics, IReadOnlyList<Cli.CheckedWorkItem> CheckedWork);
    internal sealed record FormatReply(string? Formatted, DiagnosticReply[] Diagnostics, string? Warning);
    internal sealed record TestReply(bool Passed, DiagnosticReply[] Diagnostics, IReadOnlyList<TestResult> Results);
}

internal sealed class AolMcpFiles(string root)
{
    public (string Source, string Directory) Read(string? path, string? text)
    {
        if ((path is null) == (text is null))
            throw new McpException("Pass exactly one of path or text.");
        if (text is not null)
            return (text, root);

        try
        {
            var file = ResolveFile(root, path!);
            return (File.ReadAllText(file), Path.GetDirectoryName(file)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new McpException("Cannot read the requested source file in the server's working directory.", ex);
        }
    }

    public string ResolveFixture(string directory, string path)
    {
        try
        {
            return ResolveFile(directory, path);
        }
        catch (McpException ex)
        {
            // A refused fixture is a test failure, just like a missing fixture.
            throw new EvaluationException($"Fixture refused: {ex.Message}", default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new EvaluationException("Cannot read the requested fixture in the server's working directory.", default);
        }
    }

    private string ResolveFile(string directory, string path)
    {
        const string relativePathError = "Use a relative file path within the server's working directory without '..'.";
        if (string.IsNullOrWhiteSpace(path) || path[0] is '/' or '\\' || path.Contains(':'))
            throw new McpException(relativePathError);
        char[] separators = OperatingSystem.IsWindows() ? ['/', '\\'] : ['/'];
        var parts = path.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        // On Unix a backslash is literal, but reject Windows-style parent components too.
        // Do not reinterpret a fixture's separators differently from the standalone CLI.
        if (parts.Length == 0 || parts.Any(part => part == ".." ||
            (part != "." && (part.EndsWith('.') || part.EndsWith(' '))) ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (OperatingSystem.IsWindows() ? IsWindowsDeviceName(part) : part.Contains('\\'))))
            throw new McpException(relativePathError);

        var volume = Path.GetPathRoot(root)!;
        if (OperatingSystem.IsWindows() && (volume.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(volume).DriveType == DriveType.Network))
            throw new McpException("A local working directory is required to read files.");

        // Walk from the trusted launch directory, never descend through a symlink or junction.
        // Check the source's ancestors again when resolving a fixture, not just its own basename.
        // This constrains tool arguments; it is not an OS sandbox for other processes mutating the workspace.
        var current = root;
        foreach (var part in Path.GetRelativePath(root, directory).Split(separators).Concat(parts))
        {
            if (part == ".")
                continue;
            current = Path.Combine(current, part);
            var attributes = File.GetAttributes(current);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new McpException("Links and devices are not allowed in server file paths.");
        }
        if ((File.GetAttributes(current) & FileAttributes.Directory) != 0)
            throw new McpException("The path must name a file.");
        return current;
    }

    private static bool IsWindowsDeviceName(string part)
    {
        var name = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
                name.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(name[3]));
    }
}
