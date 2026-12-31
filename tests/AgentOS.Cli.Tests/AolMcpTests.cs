using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentOS.Cli.Tests;

public sealed class AolMcpTests : IDisposable
{
    private static readonly string CliAssembly = typeof(Cli).Assembly.Location;
    private readonly string _temp = Directory.CreateTempSubdirectory("aos-mcp-").FullName;
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Ac1_ClientCanConnectAndDiscoverAllTools()
    {
        await using var client = await Connect();
        var tools = await client.ListToolsAsync(cancellationToken: _deadline.Token);
        Assert.Equal(new[]
        {
            "aol_check", "aol_explain_error", "aol_format", "aol_list_samples", "aol_list_sections",
            "aol_read_sample", "aol_read_section", "aol_search", "aol_test",
        }, tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Contains("aos mcp", (await InvokeCli("--help")).Stdout);
    }

    [Fact]
    public async Task Ac1_ClosingStdinStopsTheServer()
    {
        using var process = Process.Start(new ProcessStartInfo(Dotnet)
        {
            ArgumentList = { CliAssembly, "mcp" },
            WorkingDirectory = _temp,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync(_deadline.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await process.StandardOutput.ReadToEndAsync(_deadline.Token));
            Assert.Empty(await process.StandardError.ReadToEndAsync(_deadline.Token));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Ac2_DocsSamplesAndSearchComeFromTheVersionedBuild()
    {
        var repo = FindRepo();
        var version = (await InvokeCli("--version")).Stdout.Trim();
        await using var client = await Connect();
        foreach (var name in new[] { "reference", "guide" })
        {
            var expected = File.ReadAllText(Path.Combine(repo, "docs", "language", $"aol-{name}.md"));
            var document = await Call(client, "aol_read_section", ("document", name));
            Assert.Equal(version, String(document, "aosVersion"));
            Assert.Equal(expected, String(document, "text"));

            var list = await Call(client, "aol_list_sections", ("document", name));
            Assert.Equal(version, String(list, "aosVersion"));
            var section = list.GetProperty("sections").EnumerateArray().First(s => s.GetProperty("level").GetInt32() == 2);
            var id = RequiredString(section, "id");
            var excerpt = await Call(client, "aol_read_section", ("document", name), ("section", id));
            Assert.Equal(version, String(excerpt, "aosVersion"));
            var sectionText = String(excerpt, "text");
            Assert.StartsWith($"## {String(section, "title")}", sectionText, StringComparison.Ordinal);
            Assert.Contains(sectionText!, expected, StringComparison.Ordinal);
            Assert.NotEqual(expected, sectionText);
        }

        var search = await Call(client, "aol_search", ("query", "aOl1000"));
        Assert.Equal(version, String(search, "aosVersion"));
        Assert.Contains(search.GetProperty("matches").EnumerateArray(), hit =>
            String(hit, "document") == "reference" && String(hit, "section") == "aol1000");

        var samples = await Call(client, "aol_list_samples");
        Assert.Equal(version, String(samples, "aosVersion"));
        var sampleRoot = Path.Combine(repo, "samples");
        var expectedSamples = Directory.GetFiles(sampleRoot, "*.aol", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(sampleRoot, path).Replace('\\', '/')).Order(StringComparer.Ordinal);
        var samplePaths = samples.GetProperty("samples").EnumerateArray().Select(p => p.GetString()!).ToArray();
        Assert.NotEmpty(samplePaths);
        Assert.Equal(expectedSamples, samplePaths.Order(StringComparer.Ordinal));
        foreach (var path in samplePaths)
        {
            var sample = await Call(client, "aol_read_sample", ("sample", path));
            Assert.Equal(version, String(sample, "aosVersion"));
            Assert.Equal(File.ReadAllText(Path.Combine(sampleRoot, path)), String(sample, "text"));
        }
    }

    [Theory]
    [InlineData("module example\n#", "AOL1000")]
    [InlineData("type Note = Text", "AOL2002")]
    [InlineData("module example\ntype Note { text: Txt }", "AOL3001")]
    public async Task Ac3_DiagnosticsMatchCliAndHaveAnExplanation(string text, string code)
    {
        var path = Path.Combine(_temp, "probe.aol");
        File.WriteAllText(path, text);
        var cli = await InvokeCli("check", path);
        Assert.Equal(1, cli.Exit);
        var diagnostics = cli.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Match(line.TrimEnd('\r'), @"\((\d+),(\d+)\): (\w+) (AOL\d+): (.*)$"))
            .Select(match =>
            {
                Assert.True(match.Success);
                return (Line: int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    Column: int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    Severity: match.Groups[3].Value, Code: match.Groups[4].Value, Message: match.Groups[5].Value);
            }).ToArray();
        Assert.Contains(diagnostics, d => d.Code == code);

        await using var client = await Connect();
        foreach (var result in new[]
        {
            await Call(client, "aol_check", ("text", text)),
            await Call(client, "aol_check", ("path", "probe.aol")),
        })
        {
            Assert.False(result.GetProperty("passed").GetBoolean());
            Assert.Equal(diagnostics, result.GetProperty("diagnostics").EnumerateArray().Select(d =>
                (d.GetProperty("line").GetInt32(), d.GetProperty("column").GetInt32(),
                    RequiredString(d, "severity"), RequiredString(d, "code"), RequiredString(d, "message"))));
        }
        var explanation = await Call(client, "aol_explain_error", ("code", code));
        var markdown = String(explanation, "text");
        Assert.Equal((await InvokeCli("--version")).Stdout.Trim(), String(explanation, "aosVersion"));
        Assert.Contains("**Cause:**", markdown);
        Assert.Contains("**Fix:**", markdown);
        Assert.Contains($"```aol error {code}", markdown);
    }

    [Fact]
    public async Task CheckNamesTheWorkItemsWhoseAnswersMustFitAType()
    {
        var source = File.ReadAllText(Path.Combine(FindRepo(), "samples", "MarketBrief", "MarketBrief.aol"));
        await using var client = await Connect();

        var good = await Call(client, "aol_check", ("text", source));
        var bad = await Call(client, "aol_check", ("text", source + "\ntype Broken { text: Txt }"));

        Assert.True(good.GetProperty("passed").GetBoolean());
        Assert.Equal([("gather", "ResearchFindings"), ("compose", "Brief")],
            good.GetProperty("checkedWork").EnumerateArray().Select(item => (RequiredString(item, "workItem"), RequiredString(item, "type"))));
        Assert.Empty(bad.GetProperty("checkedWork").EnumerateArray());
    }

    [Fact]
    public async Task Ac4_ReadOnlyToolsRejectOutsideSourcesAndFixtures()
    {
        var root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        var marker = "outside-content";
        File.WriteAllText(Path.Combine(outside, "file.aol"), "module outside\n// " + marker);
        var outsideFixture = Path.Combine(outside, "fixture.json");
        File.WriteAllText(outsideFixture, """{"value":7}""");
        var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
        File.WriteAllText(Path.Combine(sub, "fixture.json"), """{"value":7}""");
        File.WriteAllText(Path.Combine(sub, "module.aol"), WithFixture("fixture.json"));
        File.WriteAllText(Path.Combine(root, "outside-test.aol"), WithFixture(outsideFixture));
        await CreateDirectoryLink(Path.Combine(root, "link"), outside);
        var before = Snapshot(_temp);

        // A loopback observer is configured as both the HTTP proxy and the PostgreSQL
        // endpoint. A local language operation must not touch either.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using (var client = await Connect(root, new Dictionary<string, string?>
        {
            ["AGENTOS_POSTGRES"] = $"Host=127.0.0.1;Port={port};Timeout=2",
            ["HTTP_PROXY"] = $"http://127.0.0.1:{port}",
            ["HTTPS_PROXY"] = $"http://127.0.0.1:{port}",
            ["ALL_PROXY"] = $"http://127.0.0.1:{port}",
            ["NO_PROXY"] = "",
        }))
        {
            await Call(client, "aol_list_sections", ("document", "guide"));
            await Call(client, "aol_read_section", ("document", "reference"), ("section", "keywords"));
            await Call(client, "aol_search", ("query", "test"));
            await Call(client, "aol_explain_error", ("code", "AOL1000"));
            var sample = Assert.IsType<string>((await Call(client, "aol_list_samples"))
                .GetProperty("samples")[0].GetString());
            await Call(client, "aol_read_sample", ("sample", sample));
            Assert.True((await Request(client, "aol_read_sample", ("sample", "../outside/file.aol"))).IsError is true);

            foreach (var tool in new[] { "aol_check", "aol_format", "aol_test" })
            {
                foreach (var path in new[] { "../outside/file.aol", Path.Combine(outside, "file.aol"),
                    "link/file.aol", @"..\outside\file.aol", @"\\127.0.0.1\share\file.aol" })
                {
                    var refusal = await Request(client, tool, ("path", path));
                    Assert.True(refusal.IsError is true);
                    var response = Assert.IsType<TextContentBlock>(Assert.Single(refusal.Content)).Text;
                    Assert.Contains(path == "link/file.aol" ? "Links" : "relative", response);
                    Assert.DoesNotContain(marker, response);
                }
                Assert.True((await Request(client, tool)).IsError is true);
                Assert.True((await Request(client, tool, ("text", ""), ("path", "sub/module.aol"))).IsError is true);
            }

            foreach (var path in new[] { "../outside/fixture.json", outsideFixture, "link/fixture.json" })
            {
                var test = await Call(client, "aol_test", ("text", WithFixture(path)));
                Assert.False(test.GetProperty("passed").GetBoolean());
                var failure = String(Assert.Single(test.GetProperty("results").EnumerateArray()), "failureReason");
                Assert.Contains("Fixture refused:", failure);
            }

            var success = await Call(client, "aol_test", ("path", "sub/module.aol"));
            Assert.True(success.GetProperty("passed").GetBoolean());
            Assert.True(Assert.Single(success.GetProperty("results").EnumerateArray()).GetProperty("passed").GetBoolean());
            Assert.Contains("[PASS] fixture check", (await InvokeCli("test", Path.Combine(sub, "module.aol"))).Stdout);
            Assert.Contains("[PASS] fixture check", (await InvokeCli("test", Path.Combine(root, "outside-test.aol"))).Stdout);
            Assert.False(listener.Pending());
        }
        Assert.Equal(before, Snapshot(_temp));
    }

    [Theory]
    [InlineData("// line comment")]
    [InlineData("/// documentation comment")]
    [InlineData("/* block comment */")]
    public async Task Ac5_FormatMatchesCliAndWarnsForEveryCommentKind(string comment)
    {
        var source = $"module example\n{comment}\ntype Note = Text\n";
        var path = Path.Combine(_temp, "format.aol");
        File.WriteAllText(path, source);
        await using var client = await Connect();
        var cli = await InvokeCli("fmt", path);
        Assert.Equal(0, cli.Exit);
        var formatted = await Call(client, "aol_format", ("text", source));
        Assert.Equal(cli.Stdout, String(formatted, "formatted"));
        Assert.Contains("Comments are not kept", String(formatted, "warning"));
        var pathResult = await Call(client, "aol_format", ("path", "format.aol"));
        Assert.Equal(cli.Stdout, String(pathResult, "formatted"));
        Assert.Equal(source, File.ReadAllText(path));

        var literal = await Call(client, "aol_format", ("text", "module example\ntest \"// not a comment\" { expect true }"));
        Assert.Null(String(literal, "warning"));
    }

    private static string WithFixture(string path) => $$"""
        module example
        test "fixture check" {
          given data = fixture({{JsonSerializer.Serialize(path)}})
          expect data.value == 7
        }
        """;

    private static string[] Snapshot(string directory) => Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
        .Select(p => $"{Path.GetRelativePath(directory, p)}:{(Directory.Exists(p) ? "directory" : Convert.ToBase64String(File.ReadAllBytes(p)))}")
        .Order(StringComparer.Ordinal).ToArray();

    private async Task CreateDirectoryLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return;
        }
        // Junctions test Windows reparse points without requiring Developer Mode or elevation.
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{path}\" \"{target}\"")
        { RedirectStandardOutput = true, UseShellExecute = false })!;
        await proc.WaitForExitAsync(_deadline.Token);
        Assert.Equal(0, proc.ExitCode);
    }

    private Task<McpClient> Connect(string? directory = null, Dictionary<string, string?>? environment = null) =>
        McpClient.CreateAsync(new StdioClientTransport(new()
        {
            // The SDK starts Windows stdio commands through cmd.exe. Resolve dotnet.exe on
            // PATH there instead of passing DOTNET_HOST_PATH (usually under Program Files).
            Command = OperatingSystem.IsWindows() ? "dotnet.exe" : Dotnet,
            Arguments = [CliAssembly, "mcp"],
            WorkingDirectory = directory ?? _temp,
            EnvironmentVariables = environment,
        }), cancellationToken: _deadline.Token);

    private ValueTask<CallToolResult> Request(McpClient client, string tool, params (string Key, string Value)[] args) =>
        client.CallToolAsync(tool, args.ToDictionary(a => a.Key, a => (object?)a.Value), cancellationToken: _deadline.Token);

    private async Task<JsonElement> Call(McpClient client, string tool, params (string Key, string Value)[] args)
    {
        var result = await Request(client, tool, args);
        Assert.False(result.IsError is true, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        Assert.True(result.StructuredContent.HasValue);
        return result.StructuredContent.Value;
    }

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) ? property.GetString() : null;

    private static string RequiredString(JsonElement value, string name) =>
        Assert.IsType<string>(String(value, name));

    private static async Task<(int Exit, string Stdout)> InvokeCli(params string[] args)
    {
        using var output = new StringWriter();
        var exit = await Cli.RunAsync(args, output, TextWriter.Null);
        return (exit, output.ToString());
    }

    private static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    private static string FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "docs", "language", "aol-reference.md")))
                return dir.FullName;
        throw new DirectoryNotFoundException("Cannot find the AOL reference in the repository.");
    }

    public void Dispose()
    {
        _deadline.Dispose();
        var link = Path.Combine(_temp, "root", "link");
        if (Directory.Exists(link))
            Directory.Delete(link); // Remove the link itself before recursive cleanup.
        Directory.Delete(_temp, recursive: true);
    }
}
