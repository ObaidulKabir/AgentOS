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
        private readonly HashSet<string> _volumes = [];

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public required string Probe { get; init; }

        public Dictionary<string, object?> Info { get; } = new()
        {
            ["OSType"] = "linux", ["OperatingSystem"] = "Docker Desktop", ["MemoryLimit"] = true, ["PidsLimit"] = true, ["CpuCfsQuota"] = true,
            ["SecurityOptions"] = new[] { "name=seccomp,profile=builtin" }, ["Runtimes"] = new Dictionary<string, object> { ["runc"] = new { } },
        };

        public Task<HostResult> RunAsync(
            IReadOnlyList<string> arguments, TimeSpan timeout, Func<Stream, CancellationToken, Task>? input = null, CutOutput? output = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments);
            HostResult Say(string text) => new(0, text, "");
            var result = arguments switch
            {
                ["info", ..] => Say(JsonSerializer.Serialize(Info)),
                ["image", "inspect", ..] => Say("null"),
                ["volume", "create", ..] when _volumes.Add(arguments[^1]) => Say(arguments[^1]),
                ["volume", "inspect", ..] => _volumes.Contains(arguments[^1]) ? Say(arguments[^1]) : new HostResult(1, "", "no such volume"),
                ["volume", "rm", var name] when _volumes.Remove(name) => Say(name),
                ["run", ..] when arguments.Any(argument => argument.Contains("dd if=/dev/zero", StringComparison.Ordinal)) => Say(Probe),
                ["run", ..] when arguments.Any(argument => argument.Contains("flock", StringComparison.Ordinal)) => Say("empty /dev/loop3\n"),
                _ => Say(""),
            };
            return Task.FromResult(result);
        }
    }
}
