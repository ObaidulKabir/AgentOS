using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentOS.Abstractions;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Sandbox;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Agent.Sandbox.Tests;

/// <summary>
/// Runs only where <c>AGENTOS_SANDBOX_LIVE</c> names the modes to test, <c>personal</c> or <c>personal,server</c>. It starts real containers
/// and pulls images, so nobody gets that from a plain test run. CI sets it, on a machine that is thrown away.
/// </summary>
internal static class Live
{
    public static readonly string[] Modes = (Environment.GetEnvironmentVariable("AGENTOS_SANDBOX_LIVE") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

    public static string? Bench => Environment.GetEnvironmentVariable("AGENTOS_SANDBOX_BENCH") is { Length: > 0 } folder ? folder : null;
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Live.Modes.Length == 0)
        {
            Skip = "AGENTOS_SANDBOX_LIVE is not set.";
        }
    }
}

public sealed class BenchFactAttribute : FactAttribute
{
    public BenchFactAttribute()
    {
        if (Live.Modes.Length == 0 || Live.Bench is null)
        {
            Skip = "AGENTOS_SANDBOX_BENCH is not set.";
        }
    }
}

public sealed class PersonalLiveTests : LiveContainerTests
{
    public PersonalLiveTests() : base(SandboxMode.Personal)
    {
    }
}

public sealed class ServerLiveTests : LiveContainerTests
{
    public ServerLiveTests() : base(SandboxMode.Server)
    {
    }

    [LiveFact]
    public async Task TheKernelACommandSeesIsGVisors()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        // gVisor reports its own kernel release without granting access to the kernel log.
        var result = await sandbox.RunAsync(Scope(), "k", Shell("uname -r"), false);
        Assert.Equal((SandboxOutcome.Exited, 0), (result.Outcome, result.ExitCode));
        Assert.EndsWith("-gvisor", result.Output.Trim(), StringComparison.Ordinal);
    }
}

/// <summary>A real container tool, and commands that try to get out (ADR-0058, decisions 2, 5, 6, 12 and 16; AOS-REQ-ISOLATED-COMMANDS AC-1, AC-3, AC-4).</summary>
public abstract class LiveContainerTests : IAsyncLifetime
{
    private readonly SandboxMode _mode;
    private readonly string _outside = Directory.CreateTempSubdirectory("aos-live-").FullName;
    private readonly string _folder;
    private readonly List<SandboxScope> _scopes = [];
    private readonly List<string> _said = [];
    private ContainerSandbox? _sandbox;

    protected LiveContainerTests(SandboxMode mode)
    {
        _mode = mode;
        _folder = Directory.CreateDirectory(Path.Combine(_outside, "app")).FullName;
        File.WriteAllText(Path.Combine(_outside, "host-secret.txt"), "host-secret");
        File.WriteAllText(Path.Combine(_folder, "a.txt"), "original");
        File.WriteAllText(Path.Combine(_folder, ".env"), "TOKEN=folder-secret");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_sandbox is not null)
        {
            foreach (var scope in _scopes)
            {
                await _sandbox.CloseAsync(scope);
            }

            foreach (var scope in _scopes)
            {
                Assert.Empty(await DockerAsync("volume", "ls", "--quiet", "--filter", "name=aos-probe"));
                Assert.Empty(await DockerAsync("ps", "--all", "--quiet", "--filter", "label=aos.sandbox=run"));
            }
        }

        Directory.Delete(_outside, recursive: true);
    }

    /// <summary>Null when this run does not test the mode. CI's own machine runs Docker as root, which only this seam allows.</summary>
    protected async Task<ContainerSandbox?> StartAsync()
    {
        if (!Live.Modes.Contains(_mode.ToString().ToLowerInvariant()))
        {
            return null;
        }

        return _sandbox = await ContainerSandbox.StartAsync(
            new ContainerTool("docker"), new SandboxSettings { Mode = _mode, Images = [WorkspaceDisk.HelperImage] }, _folder, _said.Add, new WorkspaceCopy(), allowRootEngine: true, CancellationToken.None);
    }

    protected SandboxScope Scope()
    {
        var scope = new SandboxScope("tenant", "exec-" + Guid.NewGuid().ToString("n"));
        _scopes.Add(scope);
        return scope;
    }

    private static SandboxWorkspace Workspace(long disk, long files) => new("Repo", WorkspaceSourceKind.Folder, ".", null, WorkspaceDisk.HelperImage, 1L << 30, disk, files);

    protected static SandboxCommand Shell(string script, int seconds = 60, long memory = 256L << 20, int output = 4000, long disk = 64L << 20, long files = 2000) =>
        new("Shell", Workspace(disk, files), ["bash", "-c", script], TimeSpan.FromSeconds(seconds), 1, memory, output);

    private static async Task<string[]> DockerAsync(params string[] arguments)
    {
        var result = await HostProcess.RunAsync("docker", arguments, TimeSpan.FromMinutes(1));
        Assert.True(result.Ok, result.Why);
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [LiveFact]
    public async Task ACommandRunsInItsOwnCopyOfTheFolderAndGivesItsExitCodeAndOutput()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var scope = Scope();
        var first = await sandbox.RunAsync(scope, "1", Shell("cat a.txt; echo changed > a.txt; echo problem >&2; exit 3"), false);
        Assert.Equal((SandboxOutcome.Exited, 3), (first.Outcome, first.ExitCode));
        Assert.Contains("original", first.Output, StringComparison.Ordinal);
        Assert.Contains("problem", first.Output, StringComparison.Ordinal);

        // A later command of the execution sees the change; the person's folder and another execution do not.
        Assert.Equal("changed\n", (await sandbox.RunAsync(scope, "2", Shell("cat a.txt"), true)).Output);
        Assert.Equal("original", (await sandbox.RunAsync(Scope(), "1", Shell("cat a.txt"), false)).Output);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_folder, "a.txt")));

        await sandbox.CloseAsync(scope);
        await Assert.ThrowsAsync<SandboxException>(() => sandbox.RunAsync(scope, "3", Shell("true"), true));
    }

    [LiveFact]
    public async Task AModelsRequestRunsInARealContainerAndItsResultIsJournaled()
    {
        // The whole way (AC-1): an AOL application, admission, the journal, the container, and the answer to the model.
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var tenant = new TenantId("tenant");
        var host = new Principal(new PrincipalId("host"), CommandOrigin.System);
        var scope = Scope();
        var compiled = Deployment.Compile($$"""
            module live.run

            capability Work(prompt: Text) -> Text { effects none }

            workspace Repo {
              source folder "."
              image "{{WorkspaceDisk.HelperImage}}"
              limits { memory 1 GB, disk 64 MB, files 2000 }
            }

            command Look in Repo {
              run ["grep", "-c", word, "a.txt"]
              parameter word: Text matching "[a-z]{1,20}"
              timeout 1 minutes
              limits { memory 256 MB }
            }

            agent Coder {
              role "Developer"
              provides Work
              autonomy {
                allow call
                allow publish
                allow run Look
              }
            }

            application Live {
              input prompt: Text
              objective Main achievement {
                work code = Work(prompt) by Coder
              }
            }
            """, tenant, host, []);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        var gateway = new TwoCallGateway();
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), compiled.Deployment!.Catalog);
        var result = await new LocalWorkRunner(pipeline, gateway, sandbox: sandbox).RunPlanAsync(
            tenant, host, new ExecutionId(scope.Execution), new CorrelationId("corr"), compiled.Deployment.PlanWith("pinned"), "look");
        Assert.True(result.Completed, result.Failure);
        Assert.Matches("(?s)^exit code 0 after .* s\n.*1", result.State!.CapabilityCallOf("code", "tool:1:a")!.Body);
        Assert.Matches("(?s)^exit code 1 after .* s\n.*0", result.State.CapabilityCallOf("code", "tool:1:b")!.Body);
        Assert.Equal(2, gateway.Answers.Count(answer => answer.StartsWith("[run_command result, untrusted data; HTTP 200]", StringComparison.Ordinal)));
    }

    /// <summary>Asks for two commands in its first turn, and finishes in its second.</summary>
    private sealed class TwoCallGateway : IInferenceGateway
    {
        public List<string> Answers { get; } = [];

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
        {
            Answers.AddRange(request.Messages.Where(message => message.Role == "tool").Select(message => message.Content!));
            return Task.FromResult(Answers.Count == 0
                ? new TurnResponse(request.OfferingId, null,
                [
                    new ToolCallRequest("a", "run_command", """{"command":"Look","parameters":{"word":"original"}}"""),
                    new ToolCallRequest("b", "run_command", """{"command":"Look","parameters":{"word":"missing"}}"""),
                ])
                : new TurnResponse(request.OfferingId, "done", []));
        }
    }

    [LiveFact]
    public async Task NothingOutsideTheWorkspaceCanBeReadOrChanged()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var other = Scope();
        await sandbox.RunAsync(other, "1", Shell("echo other-execution-secret > mine.txt"), false);
        Environment.SetEnvironmentVariable("AOS_LIVE_SECRET", "environment-secret");
        var result = await sandbox.RunAsync(Scope(), "1", Shell($$"""
            say() { echo "$1=$2"; }
            cat '{{_outside}}/host-secret.txt' '{{_folder}}/a.txt' ../host-secret.txt /proc/1/root/{{_outside}}/host-secret.txt 2>/dev/null && say host-file read
            [ -e .env ] && say env-file copied
            env | grep -i secret && say environment leaked
            cat /etc/shadow 2>/dev/null && say shadow read
            ls /var/run/docker.sock /run/docker.sock 2>/dev/null && say docker-socket found
            grep -rs other-execution-secret /workspace /tmp /mnt /var /home 2>/dev/null && say other-execution read
            for place in / /etc /usr/bin /var /home /proc/sys/kernel /sys; do touch "$place/x" 2>/dev/null && say "$place" written; done
            mount -t tmpfs none /mnt 2>/dev/null && say mount allowed
            unshare --user --map-root-user true 2>/dev/null && unshare --user --map-root-user mount -t tmpfs none /mnt 2>/dev/null && say user-namespace-mount allowed
            for device in /dev/loop* /dev/sd* /dev/nvme* /dev/mem /dev/kmsg; do [ -r "$device" ] && say "$device" readable; done
            su -c true root 2>/dev/null </dev/null && say root reached
            echo "user=$(id -u)"
            grep -E '^(CapEff|CapPrm|CapBnd|NoNewPrivs):' /proc/self/status | tr -d '\t'
            """), false);
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        Assert.Contains("user=10001", lines);
        Assert.Contains("CapEff:0000000000000000", lines);
        Assert.Contains("CapPrm:0000000000000000", lines);
        Assert.Contains("CapBnd:0000000000000000", lines);
        if (_mode == SandboxMode.Personal)
        {
            Assert.Contains("NoNewPrivs:1", lines);
        }

        Assert.All(lines, line => Assert.Matches("^(user=10001|Cap(Eff|Prm|Bnd):0+|NoNewPrivs:1)$", line));
        Assert.Contains(_said, line => line.Contains(".env", StringComparison.Ordinal));
    }

    [LiveFact]
    public async Task ACommandHasNoNetwork()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var result = await sandbox.RunAsync(Scope(), "1", Shell("""
            for address in 1.1.1.1/443 169.254.169.254/80 172.17.0.1/22 172.17.0.1/5432; do
              timeout 5 bash -c "echo > /dev/tcp/$address" 2>/dev/null && echo "reached $address"
            done
            getent hosts example.com && echo "resolved"
            tail -n +3 /proc/net/dev | cut -d: -f1 | tr -d ' ' | grep -v '^lo$' && echo "has an interface"
            echo end
            """), false);
        Assert.Equal("end\n", result.Output);
    }

    [LiveFact]
    public async Task ACommandPastItsTimeIsStoppedWithEverythingItStarted()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        var result = await sandbox.RunAsync(Scope(), "1", Shell("trap '' TERM INT; echo begun; sleep 300 & sleep 300", seconds: 5), false);
        Assert.Equal((SandboxOutcome.Stopped, null), (result.Outcome, result.ExitCode));
        Assert.Equal("begun\n", result.Output);
        Assert.InRange(result.Duration.TotalSeconds, 5, 30);
        Assert.InRange(watch.Elapsed.TotalSeconds, 5, 90);
        Assert.Empty(await DockerAsync("ps", "--all", "--quiet", "--filter", "label=aos.sandbox=run"));
    }

    [LiveFact]
    public async Task ACommandLeftRunningIsKilled()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        // More than once: the container tool may say that the command ended before it has removed the container.
        var scope = Scope();
        for (var round = 0; round < 6; round++)
        {
            var running = sandbox.RunAsync(scope, "left", Shell("echo begun; sleep 300", seconds: 120), round > 0);
            for (var attempt = 0; attempt < 300 && (await DockerAsync("ps", "--quiet", "--filter", "label=aos.sandbox=run")).Length == 0; attempt++)
            {
                await Task.Delay(100);
            }

            // The command of another call is left alone.
            await sandbox.StopAsync(scope, "another");
            Assert.Single(await DockerAsync("ps", "--quiet", "--filter", "label=aos.sandbox=run"));
            await sandbox.StopAsync(scope, "left");
            await Assert.ThrowsAsync<SandboxOutcomeUnknownException>(() => running);
            Assert.Empty(await DockerAsync("ps", "--all", "--quiet", "--filter", "label=aos.sandbox=run"));
        }
    }

    [LiveFact]
    public async Task ACancelledRunLeavesNothingRunning()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        using var cancel = new CancellationTokenSource();
        var running = sandbox.RunAsync(Scope(), "1", Shell("sleep 300", seconds: 120), false, cancel.Token);
        for (var attempt = 0; attempt < 60 && (await DockerAsync("ps", "--quiet", "--filter", "label=aos.sandbox=run")).Length == 0; attempt++)
        {
            await Task.Delay(500);
        }

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(await DockerAsync("ps", "--all", "--quiet", "--filter", "label=aos.sandbox=run"));
    }

    [LiveFact]
    public async Task ACommandPastItsMemoryIsKilled()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        // Every time it is killed. Docker says in most rounds, but not in all, that memory was the reason.
        var scope = Scope();
        var outcomes = new List<SandboxOutcome>();
        for (var round = 0; round < (_mode == SandboxMode.Personal ? 10 : 1); round++)
        {
            var result = await sandbox.RunAsync(scope, "call-" + round, Shell("exec tail /dev/zero", memory: 128L << 20), round > 0);
            Assert.True(result.Outcome == SandboxOutcome.OutOfMemory || result.ExitCode is 137, $"{result.Outcome} {result.ExitCode} {result.Output}");
            outcomes.Add(result.Outcome);
        }

        if (_mode == SandboxMode.Personal)
        {
            Assert.Contains(SandboxOutcome.OutOfMemory, outcomes);
        }
    }

    [LiveFact]
    public async Task TheDiskAndFileLimitsHold()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var scope = Scope();
        var full = await sandbox.RunAsync(scope, "1", Shell("dd if=/dev/zero of=big bs=1M count=200 2>&1; stat -c %s big"), false);
        Assert.Contains("No space left on device", full.Output, StringComparison.Ordinal);
        Assert.InRange(long.Parse(full.Output.Trim().Split('\n')[^1]), 1, 64L << 20);

        var files = await sandbox.RunAsync(scope, "2", Shell("rm big; for i in $(seq 5000); do : > f$i || break; done 2>/dev/null; ls | wc -l"), true);
        Assert.InRange(int.Parse(files.Output.Trim()), 1000, 2100);

        var temporary = await sandbox.RunAsync(Scope(), "1", Shell("dd if=/dev/zero of=/tmp/big bs=1M count=400 2>&1 | tail -1; stat -c %s /tmp/big"), false);
        Assert.InRange(long.Parse(temporary.Output.Trim().Split('\n')[^1]), 1, 128L << 20);
    }

    [LiveFact]
    public async Task TheProcessLimitHoldsAndOutputIsCut()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var many = await sandbox.RunAsync(Scope(), "1", Shell("for i in $(seq 2000); do sleep 60 & done 2>/dev/null; echo started $(jobs -p | wc -l)", seconds: 45, memory: 1L << 30), false);
        if (many.Outcome == SandboxOutcome.Exited && Regex.Match(many.Output, @"started (\d+)") is { Success: true } count)
        {
            Assert.InRange(int.Parse(count.Groups[1].Value), 1, 512);
        }

        var loud = await sandbox.RunAsync(Scope(), "1", Shell("echo START; head -c 50000000 /dev/zero | tr '\\0' x; echo; echo END"), false);
        Assert.InRange(loud.Output.Length, 3000, 4000);
        Assert.StartsWith("START\nxxx", loud.Output, StringComparison.Ordinal);
        Assert.EndsWith("xxx\nEND\n", loud.Output, StringComparison.Ordinal);
    }

    [LiveFact]
    public async Task AProgramThatIsNotThereIsAnAnswerNotACrash()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var missing = Shell("true") with { Arguments = ["no-such-program"] };
        try
        {
            Assert.NotEqual(0, (await sandbox.RunAsync(Scope(), "1", missing, false)).ExitCode);
        }
        catch (SandboxException ex)
        {
            Assert.Contains("could not be started", ex.Message, StringComparison.Ordinal);
        }
    }

    [LiveFact]
    public async Task ClosingAnExecutionLeavesNoVolumeAndNoAttachedDisk()
    {
        if (await StartAsync() is not { } sandbox)
        {
            return;
        }

        var scope = Scope();
        await sandbox.OpenAsync(scope, Workspace(64L << 20, 2000));
        await sandbox.OpenAsync(scope, Workspace(64L << 20, 2000));
        var volume = Assert.Single(await DockerAsync("volume", "ls", "--quiet", "--filter", "label=aos.sandbox=workspace"));
        Assert.Contains(AttachedDisks(), file => file.Contains(volume, StringComparison.Ordinal));
        await sandbox.CloseAsync(scope);
        Assert.Empty(await DockerAsync("volume", "ls", "--quiet", "--filter", "label=aos.sandbox=workspace"));
        Assert.DoesNotContain(AttachedDisks(), file => file.Contains(volume, StringComparison.Ordinal));
    }

    private static string[] AttachedDisks() => Directory.GetDirectories("/sys/block", "loop*")
        .Select(device => Path.Combine(device, "loop", "backing_file")).Where(File.Exists).Select(File.ReadAllText).ToArray();
}

/// <summary>Times a real build and test in both kinds of container, for ADR-0058. The folder holds a restored project, because commands have no network.</summary>
public sealed class BenchTests
{
    [BenchFact]
    public async Task ABuildAndTestWithAndWithoutGVisor()
    {
        var image = Environment.GetEnvironmentVariable("AGENTOS_SANDBOX_BENCH_IMAGE")!;
        var project = Environment.GetEnvironmentVariable("AGENTOS_SANDBOX_BENCH_PROJECT")!;
        var workspace = new SandboxWorkspace("Bench", WorkspaceSourceKind.Folder, ".", null, image, 6L << 30, 6L << 30, 200_000);
        var rows = new List<string> { "| Container | Copy | Build | Test | Build again |", "| --- | --- | --- | --- | --- |" };
        foreach (var mode in Live.Modes.Select(mode => Enum.Parse<SandboxMode>(mode, ignoreCase: true)))
        {
            var sandbox = await ContainerSandbox.StartAsync(
                new ContainerTool("docker"), new SandboxSettings { Mode = mode, Images = [image] }, Live.Bench!, _ => { }, new WorkspaceCopy(), allowRootEngine: true, CancellationToken.None);
            var scope = new SandboxScope("bench", "exec-" + mode);
            var copying = Stopwatch.StartNew();
            await sandbox.OpenAsync(scope, workspace);
            var times = new List<string> { Seconds(copying.Elapsed) };
            string[][] commands =
            [
                ["dotnet", "build", project, "--no-restore", "--nologo", "-v", "q"],
                ["dotnet", "test", project, "--no-build", "--nologo", "-v", "q"],
                ["dotnet", "build", project, "--no-restore", "--nologo", "-v", "q", "--no-incremental"],
            ];
            foreach (var arguments in commands)
            {
                var result = await sandbox.RunAsync(scope, "c" + times.Count, new SandboxCommand("Bench", workspace, arguments, TimeSpan.FromMinutes(12), 4, 6L << 30, 8000), times.Count > 1);
                Assert.True(result is { Outcome: SandboxOutcome.Exited, ExitCode: 0 }, $"{mode} {string.Join(' ', arguments)}: {result.Outcome} {result.ExitCode}\n{result.Output}");
                times.Add(Seconds(result.Duration));
            }

            await sandbox.CloseAsync(scope);
            rows.Add($"| {(mode == SandboxMode.Server ? "gVisor (runsc)" : "normal (runc)")} | {string.Join(" | ", times)} |");
        }

        if (Environment.GetEnvironmentVariable("AGENTOS_SANDBOX_BENCH_OUT") is { Length: > 0 } file)
        {
            await File.AppendAllLinesAsync(file, rows);
        }
    }

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
}
