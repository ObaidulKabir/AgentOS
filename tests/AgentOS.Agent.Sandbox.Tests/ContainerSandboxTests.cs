using System.Text.Json;
using AgentOS.Gateways.Sandbox;

namespace AgentOS.Agent.Sandbox.Tests;

/// <summary>What the container backend asks for and refuses, checked without a container tool (ADR-0058, decisions 6, 12, 14 and 16).</summary>
public class ContainerSandboxTests
{
    internal const string Image = "example.com/sdk@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly SandboxScope Scope = new("tenant", "exec-1");
    private static readonly SandboxSettings Settings = new() { Images = [Image] };

    private static SandboxWorkspace Workspace(string location = ".", string image = Image) =>
        new("Repo", WorkspaceSourceKind.Folder, location, null, image, 1L << 30, 1L << 30, 1000);

    private static SandboxCommand Command(params string[] arguments) =>
        new("Test", Workspace(), arguments, TimeSpan.FromMinutes(1), 1.5m, 1L << 30, 1000);

    private static async Task<(ContainerSandbox Sandbox, FakeTool Tool, List<string> Said)> StartAsync(
        SandboxSettings? settings = null, Action<Dictionary<string, object?>>? info = null, string probe = "enforced")
    {
        var tool = new FakeTool { Probe = probe };
        info?.Invoke(tool.Info);
        var said = new List<string>();
        var sandbox = await ContainerSandbox.StartAsync(tool, settings ?? Settings, Path.GetTempPath(), said.Add, new WorkspaceCopy(), allowRootEngine: false, CancellationToken.None);
        return (sandbox, tool, said);
    }

    private static async Task<string> RefusalAsync(SandboxSettings? settings = null, Action<Dictionary<string, object?>>? info = null, string probe = "enforced") =>
        (await Assert.ThrowsAsync<SandboxException>(() => StartAsync(settings, info, probe))).Message;

    [Fact]
    public async Task OnePersonsMachineIsAllowedWithAWarning()
    {
        var (_, _, said) = await StartAsync();
        Assert.Contains(said, line => line.Contains("isolates less than gVisor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerWithoutGVisorIsRefused()
    {
        var server = Settings with { Mode = SandboxMode.Server };
        var refusal = await RefusalAsync(server, info => info["SecurityOptions"] = new[] { "name=seccomp,profile=builtin", "name=rootless" });
        Assert.Contains("gVisor", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerRunsEveryCommandUnderGVisor()
    {
        var (sandbox, _, said) = await StartAsync(Settings with { Mode = SandboxMode.Server }, info =>
        {
            info["SecurityOptions"] = new[] { "name=seccomp,profile=builtin", "name=rootless" };
            info["Runtimes"] = new Dictionary<string, object> { ["runc"] = new { }, ["runsc"] = new { } };
        });
        Assert.Empty(said);
        var arguments = sandbox.CreateArguments("c", Scope, "k", Command("true"), Image, "/dev/loop1");
        Assert.Equal("runsc", arguments[arguments.ToList().IndexOf("--runtime") + 1]);
    }

    [Theory]
    [InlineData(SandboxMode.Personal)]
    [InlineData(SandboxMode.Server)]
    public async Task ARootEngineOnTheMachineItselfIsRefused(SandboxMode mode)
    {
        var refusal = await RefusalAsync(Settings with { Mode = mode }, info => info["OperatingSystem"] = "Ubuntu 24.04");
        Assert.Contains("runs as root", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DockerDesktopIsNoServer() =>
        Assert.Contains("runs as root", await RefusalAsync(Settings with { Mode = SandboxMode.Server }), StringComparison.Ordinal);

    [Theory]
    [InlineData("not enforced")]
    [InlineData("not writable")]
    [InlineData("")]
    public async Task ADiskLimitThatDoesNotHoldIsRefused(string probe) =>
        Assert.Contains("disk limit does not hold", await RefusalAsync(probe: probe), StringComparison.Ordinal);

    [Theory]
    [InlineData("MemoryLimit")]
    [InlineData("PidsLimit")]
    [InlineData("CpuCfsQuota")]
    public async Task AnEngineWithoutALimitIsRefused(string limit) =>
        Assert.Contains("cannot enforce", await RefusalAsync(info: info => info[limit] = false), StringComparison.Ordinal);

    [Fact]
    public async Task AnEngineWithoutItsSystemCallFilterIsRefused() =>
        Assert.Contains("seccomp", await RefusalAsync(info: info => info["SecurityOptions"] = new[] { "name=seccomp,profile=unconfined" }), StringComparison.Ordinal);

    [Fact]
    public async Task TheContainerIsClosedAndArgumentsStayArguments()
    {
        var (sandbox, _, _) = await StartAsync();
        var arguments = sandbox.CreateArguments("c", Scope, "k", Command("dotnet", "test", "--filter", "a; rm -rf / --privileged"), Image, "/dev/loop7").ToList();
        string After(string option) => arguments[arguments.IndexOf(option) + 1];
        Assert.Equal("none", After("--network"));
        Assert.Contains("--read-only", arguments);
        Assert.Equal("10001:10001", After("--user"));
        Assert.Equal("ALL", After("--cap-drop"));
        Assert.Equal("no-new-privileges", After("--security-opt"));
        Assert.Equal("never", After("--pull"));
        Assert.Equal("512", After("--pids-limit"));
        Assert.Equal((1L << 30).ToString(), After("--memory"));
        Assert.Equal(After("--memory"), After("--memory-swap"));
        Assert.Equal("1.5", After("--cpus"));
        Assert.Equal("dotnet", After("--entrypoint"));
        // Everything after the image is the program's, whatever it looks like.
        Assert.Equal(["test", "--filter", "a; rm -rf / --privileged"], arguments[(arguments.IndexOf(Image) + 1)..]);
        var options = arguments[..arguments.IndexOf(Image)];
        Assert.DoesNotContain(options, option => option is "--privileged" or "--cap-add" or "--device" or "--volume" or "-v");
        Assert.Equal("type=volume,dst=/workspace,volume-driver=local,volume-opt=type=ext4,volume-opt=device=/dev/loop7,\"volume-opt=o=nosuid,nodev\"", Assert.Single(options, option => option.Contains("dst=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnImageTheDeploymentDoesNotAllowIsRefused()
    {
        var (sandbox, tool, _) = await StartAsync();
        tool.Calls.Clear();
        var other = Image[..^1] + "0";
        await Assert.ThrowsAsync<SandboxException>(() => sandbox.OpenAsync(Scope, Workspace(image: other)));
        await Assert.ThrowsAsync<SandboxException>(() => sandbox.OpenAsync(Scope, Workspace(image: "example.com/sdk:latest")));
        Assert.Empty(tool.Calls);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("sub/../../elsewhere")]
    public async Task AFolderOutsideTheApplicationIsRefusedUnlessTheDeploymentNamesIt(string folder)
    {
        var (sandbox, tool, _) = await StartAsync();
        tool.Calls.Clear();
        var refused = await Assert.ThrowsAsync<SandboxException>(() => sandbox.OpenAsync(Scope, Workspace(folder)));
        Assert.Contains("outside the application's own folder", refused.Message, StringComparison.Ordinal);
        Assert.Empty(tool.Calls);
    }

    [Fact]
    public async Task AWorkspaceThatWentMissingIsNotReplacedBehindTheModelsBack()
    {
        var (sandbox, tool, _) = await StartAsync();
        var refused = await Assert.ThrowsAsync<SandboxException>(() => sandbox.RunAsync(Scope, "k", Command("true"), workspaceUsed: true));
        Assert.Contains("is gone", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(tool.Calls, call => call[0] == "create");
    }

    [Fact]
    public async Task ACommandThatMayHaveStartedIsNeverReportedAsNotRun()
    {
        // Docker hangs after the command started: "nothing ran" would be a guess, and could make somebody run it again.
        var (sandbox, tool, _) = await StartAsync();
        tool.Ready = tool.ReadsInput = true;
        await sandbox.OpenAsync(Scope, Workspace() with { Location = Directory.CreateTempSubdirectory("aos-empty-").FullName });
        tool.HangsAfterStart = true;
        await Assert.ThrowsAsync<SandboxOutcomeUnknownException>(() => sandbox.RunAsync(Scope, "k", Command("true"), workspaceUsed: false));
        Assert.Contains(tool.Calls, call => call is ["rm", "--force", ..]);
    }

    [Theory]
    [InlineData("killed,killed,memory", SandboxOutcome.OutOfMemory)]
    [InlineData("killed", SandboxOutcome.Exited)]
    [InlineData("killed,killed,gone", null)]
    [InlineData("killed,removing", null)]
    public async Task AKilledCommandIsReportedOnlyOnceTheContainerToolSaysWhy(string states, SandboxOutcome? expected)
    {
        // Docker can end a command first, and say later that memory was the reason or that somebody else stopped it.
        var (sandbox, tool, _) = await StartAsync();
        tool.Ready = tool.ReadsInput = true;
        await sandbox.OpenAsync(Scope, Workspace() with { Location = Directory.CreateTempSubdirectory("aos-empty-").FullName });
        tool.States = new Queue<string>(states.Split(','));
        var running = sandbox.RunAsync(Scope, "k", Command("true"), workspaceUsed: false);
        if (expected is null)
        {
            await Assert.ThrowsAsync<SandboxOutcomeUnknownException>(() => running);
            return;
        }

        var result = await running;
        Assert.Equal((expected.Value, expected == SandboxOutcome.Exited ? 137 : (int?)null), (result.Outcome, result.ExitCode));
    }

    [Fact]
    public async Task AFolderThatCannotBeCopiedIsRefusedAndNothingIsLeft()
    {
        var folder = Directory.CreateTempSubdirectory("aos-locked-");
        var file = Path.Combine(folder.FullName, "locked.txt");
        try
        {
            using (var locked = new FileStream(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var tool = new FakeTool { Probe = "enforced", ReadsInput = true };
                var sandbox = await ContainerSandbox.StartAsync(tool, Settings, folder.FullName, _ => { }, new WorkspaceCopy(), allowRootEngine: false, CancellationToken.None);
                var refused = await Assert.ThrowsAsync<SandboxException>(() => sandbox.OpenAsync(Scope, Workspace()));
                Assert.Contains("locked.txt", refused.Message, StringComparison.Ordinal);
                Assert.Empty(tool.Volumes);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WhatADeadHostLeftBehindIsRemovedWhenItsTimeIsOver()
    {
        var tool = new FakeTool { Probe = "enforced", Listed = "old 1000\nnew 99999999999\nodd\n" };
        tool.Volumes.UnionWith(["old", "new", "odd"]);
        await ContainerSandbox.StartAsync(tool, Settings, Path.GetTempPath(), _ => { }, new WorkspaceCopy(), allowRootEngine: false, CancellationToken.None);
        Assert.Equal(["new", "odd"], tool.Volumes.Order());
        Assert.Equal(["old"], tool.Calls.Where(call => call is ["rm", ..]).Select(call => call[^1]));
    }

    [Fact]
    public void AProgramIsFoundOnThePathAndNeverInTheCurrentFolder()
    {
        Assert.True(Path.IsPathFullyQualified(HostProcess.Find("git")));
        var planted = Path.Combine(Environment.CurrentDirectory, OperatingSystem.IsWindows() ? "aos-planted.exe" : "aos-planted");
        File.WriteAllText(planted, "");
        try
        {
            Assert.Throws<System.ComponentModel.Win32Exception>(() => HostProcess.Find("aos-planted"));
        }
        finally
        {
            File.Delete(planted);
        }
    }

    [Theory]
    [InlineData("""{"images":["ubuntu:latest"]}""")]
    [InlineData("""{"images":[null]}""")]
    [InlineData("""{"images":null}""")]
    [InlineData("""{"mode":"any"}""")]
    [InlineData("""{"mode":7}""")]
    [InlineData("""{"image":[]}""")]
    [InlineData("null")]
    [InlineData("{")]
    public void SettingsThatAreNotClearAreRefused(string json) => Assert.Throws<SandboxException>(() => SandboxSettings.Parse(json));

    [Fact]
    public void SettingsAreRead()
    {
        var settings = SandboxSettings.Parse($$"""{"mode":"server","images":["{{Image}}"],"folders":["../shop"],"keep":[".env.example"]}""");
        Assert.Equal(SandboxMode.Server, settings.Mode);
        Assert.Equal([Image], settings.Images);
        Assert.Equal(SandboxMode.Personal, SandboxSettings.Parse("{}").Mode);
    }

    /// <summary>Answers like Docker Desktop does, and records what it was asked.</summary>
    private sealed class FakeTool : IContainerTool
    {
        public HashSet<string> Volumes { get; } = [];

        public string Listed { get; init; } = "";

        public bool Ready { get; set; }

        public bool HangsAfterStart { get; set; }

        public bool ReadsInput { get; set; }

        /// <summary>What the container tool says about a command that ended, one answer after another; the last one stays.</summary>
        public Queue<string>? States { get; set; }

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public required string Probe { get; init; }

        public Dictionary<string, object?> Info { get; } = new()
        {
            ["OSType"] = "linux", ["OperatingSystem"] = "Docker Desktop", ["MemoryLimit"] = true, ["PidsLimit"] = true, ["CpuCfsQuota"] = true,
            ["SecurityOptions"] = new[] { "name=seccomp,profile=builtin" }, ["Runtimes"] = new Dictionary<string, object> { ["runc"] = new { } },
        };

        public async Task<HostResult> RunAsync(
            IReadOnlyList<string> arguments, TimeSpan timeout, Func<Stream, CancellationToken, Task>? input = null, CutOutput? output = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments);
            if (HangsAfterStart && arguments is ["container", "inspect", ..])
            {
                throw new TimeoutException("no answer");
            }

            if (ReadsInput && input is not null)
            {
                await input(new MemoryStream(), cancellationToken);
            }

            HostResult Say(string text) => new(0, text, "");
            var result = arguments switch
            {
                ["info", ..] => Say(JsonSerializer.Serialize(Info)),
                ["container", "inspect", ..] when States is { } states => (states.Count > 1 ? states.Dequeue() : states.Peek()) switch
                {
                    "gone" => new HostResult(1, "", "no such container"),
                    var state => Say(JsonSerializer.Serialize(new
                    {
                        Status = state == "removing" ? state : "exited", Running = false, StartedAt = "2026-01-01T00:00:00Z", ExitCode = 137, OOMKilled = state == "memory", Error = "",
                    })),
                },
                ["image", "inspect", ..] => Say("null"),
                ["ps", ..] or ["volume", "ls", ..] => Say(Listed),
                ["volume", "create", ..] when Volumes.Add(arguments[^1]) => Say(arguments[^1]),
                ["volume", "inspect", ..] => Volumes.Contains(arguments[^1]) ? Say(arguments[^1]) : new HostResult(1, "", "no such volume"),
                ["volume", "rm", var name] when Volumes.Remove(name) => Say(name),
                ["run", ..] when arguments.Any(argument => argument.Contains("dd if=/dev/zero", StringComparison.Ordinal)) => Say(Probe),
                ["run", ..] when arguments.Any(argument => argument.Contains("flock", StringComparison.Ordinal)) => Say((Ready ? "ready" : "empty") + " /dev/loop3\n"),
                _ => Say(""),
            };
            return result;
        }
    }
}
