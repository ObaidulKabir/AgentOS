using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentOS.Gateways.Sandbox;

namespace AgentOS.Agent.Sandbox;

/// <summary>
/// Runs declared commands in Docker containers that are closed by default (ADR-0058, decisions 2, 6, 12 and 16). Each command gets a new
/// container, and only the execution's own workspace is writable. The user's folder is never mounted: a workspace is a copy, on a disk of fixed size.
/// </summary>
public sealed class ContainerSandbox : ICommandSandbox
{
    private const int MaxProcesses = 512;

    /// <summary>128 + SIGKILL: how a command ends that was killed, by whatever.</summary>
    private const int KilledExitCode = 137;
    private const long MaxTemporaryBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan LongestKept = TimeSpan.FromDays(30);
    private const long MinDiskBytes = 16L * 1024 * 1024;

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CopyTime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PullTime = TimeSpan.FromMinutes(30);

    private readonly IContainerTool _tool;
    private readonly SandboxSettings _settings;
    private readonly WorkspaceCopy _copy;
    private readonly string _applicationFolder;
    private readonly Action<string> _say;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _checkedImages = new(StringComparer.Ordinal);

    private ContainerSandbox(IContainerTool tool, SandboxSettings settings, string applicationFolder, Action<string> say, WorkspaceCopy copy)
    {
        _tool = tool;
        _settings = settings;
        _applicationFolder = Path.GetFullPath(applicationFolder);
        _say = say;
        _copy = copy;
    }

    /// <summary>Checks that this machine can keep the sandbox's promises, and refuses to start when it cannot.</summary>
    /// <param name="applicationFolder">The folder of the application's file. A workspace's relative folder starts from it.</param>
    /// <param name="say">Takes a line for the person who runs this: a warning, a download, a file left out.</param>
    /// <exception cref="SandboxException">There is no container tool, or it cannot isolate a command as the mode asks.</exception>
    public static Task<ContainerSandbox> StartAsync(
        SandboxSettings settings, string applicationFolder, Action<string> say, CancellationToken cancellationToken = default) =>
        StartAsync(new ContainerTool("docker"), settings, applicationFolder, say, new WorkspaceCopy(settings.Keep), allowRootEngine: false, cancellationToken);

    /// <param name="allowRootEngine">Test seam: a throwaway CI machine runs Docker as root, which a real deployment is refused for.</param>
    internal static async Task<ContainerSandbox> StartAsync(
        IContainerTool tool, SandboxSettings settings, string applicationFolder, Action<string> say, WorkspaceCopy copy, bool allowRootEngine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(say);
        var sandbox = new ContainerSandbox(tool, settings, applicationFolder, say, copy);
        await sandbox.CheckEngineAsync(allowRootEngine, cancellationToken).ConfigureAwait(false);
        await sandbox.EnsureImageAsync(WorkspaceDisk.HelperImage, cancellationToken).ConfigureAwait(false);
        await sandbox.RemoveOverdueAsync(cancellationToken).ConfigureAwait(false);
        await sandbox.ProveDiskLimitAsync(cancellationToken).ConfigureAwait(false);
        if (settings.Mode == SandboxMode.Personal)
        {
            say("commands run in a normal container, which isolates less than gVisor. Use it on your own machine and for code you trust, never on a server or for other people.");
        }

        return sandbox;
    }

    public async Task OpenAsync(SandboxScope scope, SandboxWorkspace workspace, CancellationToken cancellationToken = default)
    {
        var (source, name) = Resolve(scope, workspace);
        var gate = _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await AttachAsync(name, cancellationToken).ConfigureAwait(false) is not { Ready: true })
            {
                await MakeAsync(scope, source, name, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SandboxResult> RunAsync(
        SandboxScope scope, string callKey, SandboxCommand command, bool workspaceUsed, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callKey);
        ArgumentNullException.ThrowIfNull(command);
        if (command.Arguments.Count == 0 || string.IsNullOrWhiteSpace(command.Arguments[0]))
        {
            throw new SandboxException($"Command '{command.Name}' names no program.");
        }

        var (source, name) = Resolve(scope, command.Workspace);
        await EnsureImageAsync(source.Image!, cancellationToken).ConfigureAwait(false);
        string device;
        var gate = _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var disk = await AttachAsync(name, cancellationToken).ConfigureAwait(false);
            if (disk is not { Ready: true })
            {
                if (workspaceUsed)
                {
                    throw new SandboxException($"The copy of workspace '{source.Name}' that earlier commands used is gone, so '{command.Name}' was not run on a fresh one.");
                }

                disk = await MakeAsync(scope, source, name, cancellationToken).ConfigureAwait(false);
            }

            device = disk.Device;
        }
        finally
        {
            gate.Release();
        }

        var container = "aos-run-" + Guid.NewGuid().ToString("n");
        try
        {
            var created = await ToolAsync(CreateArguments(container, scope, callKey, command, source.Image!, device), Short, cancellationToken).ConfigureAwait(false);
            if (!created.Ok)
            {
                throw new SandboxException($"Command '{command.Name}' could not be started: {created.Why}");
            }

            return await RunToEndAsync(container, command, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Not cancellable: a container must never outlive the run that owns it.
            await RemoveContainerAsync(container).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(SandboxScope scope, string callKey, CancellationToken cancellationToken = default) =>
        await RemoveContainersAsync(["label=aos.call=" + CallId(scope, callKey)], cancellationToken).ConfigureAwait(false);

    public async Task CloseAsync(SandboxScope scope, CancellationToken cancellationToken = default)
    {
        await RemoveContainersAsync(["label=aos.execution=" + ExecutionId(scope)], cancellationToken).ConfigureAwait(false);
        var volumes = await MustAsync(["volume", "ls", "--quiet", "--filter", "label=aos.execution=" + ExecutionId(scope)], "The execution's workspaces could not be listed", cancellationToken).ConfigureAwait(false);
        foreach (var name in Lines(volumes.Output))
        {
            await DeleteAsync(name, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The arguments that close a command's container (decision 6). Every one of them is a limit a test checks.</summary>
    internal IReadOnlyList<string> CreateArguments(string container, SandboxScope scope, string callKey, SandboxCommand command, string image, string device)
    {
        var temporary = Math.Min(MaxTemporaryBytes, command.MemoryBytes / 2);
        List<string> arguments =
        [
            "create", "--name", container,
            "--label", "aos.sandbox=run", "--label", "aos.execution=" + ExecutionId(scope), "--label", "aos.call=" + CallId(scope, callKey),
            "--label", Deadline(command.Timeout + TimeSpan.FromMinutes(5)),
            .. Closed(command.MemoryBytes, command.Cpus),
            "--init", "--no-healthcheck",
            "--tmpfs", $"/tmp:rw,nosuid,nodev,mode=1777,size={temporary.ToString(CultureInfo.InvariantCulture)}",
            "--mount", WorkspaceMount(device),
            "--workdir", "/workspace",
            "--env", "HOME=/tmp",
            "--entrypoint", command.Arguments[0],
            image,
            .. command.Arguments.Skip(1),
        ];
        return arguments;
    }

    /// <summary>What every container that touches untrusted content gets: no network, no rights, nothing writable but what is mounted, and limits.</summary>
    private List<string> Closed(long memoryBytes, decimal cpus)
    {
        var memory = memoryBytes.ToString(CultureInfo.InvariantCulture);
        List<string> arguments =
        [
            "--pull", "never",
            "--network", "none",
            "--read-only",
            "--user", WorkspaceDisk.User,
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--ipc", "private",
            "--hostname", "sandbox",
            "--log-driver", "none",
            "--pids-limit", MaxProcesses.ToString(CultureInfo.InvariantCulture),
            "--memory", memory, "--memory-swap", memory,
            "--cpus", cpus.ToString(CultureInfo.InvariantCulture),
            "--ulimit", "core=0:0",
        ];
        if (_settings.Mode == SandboxMode.Server)
        {
            arguments.AddRange(["--runtime", "runsc"]);
        }

        return arguments;
    }

    private static string WorkspaceMount(string device) =>
        $"type=volume,dst=/workspace,volume-driver=local,volume-opt=type=ext4,volume-opt=device={device},\"volume-opt=o=nosuid,nodev\"";

    private async Task<SandboxResult> RunToEndAsync(string container, SandboxCommand command, CancellationToken cancellationToken)
    {
        var output = new CutOutput(command.OutputChars);
        using var client = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watch = Stopwatch.StartNew();
        var running = _tool.RunAsync(["start", "--attach", container], command.Timeout + TimeSpan.FromMinutes(5), output: output, cancellationToken: client.Token);
        var killed = false;
        try
        {
            if (await Task.WhenAny(running, Task.Delay(command.Timeout, client.Token)).ConfigureAwait(false) != running)
            {
                cancellationToken.ThrowIfCancellationRequested();
                killed = await KillAsync(container).ConfigureAwait(false);
            }

            watch.Stop();
            await running.WaitAsync(Short, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or Win32Exception)
        {
            throw new SandboxOutcomeUnknownException($"Command '{command.Name}' was started, and the container tool stopped answering: {ex.Message}", ex);
        }
        finally
        {
            await client.CancelAsync().ConfigureAwait(false);
        }

        var state = await StateAsync(container).ConfigureAwait(false);
        for (var asked = 0; asked < 8 && !killed && state is { ExitCode: KilledExitCode, OutOfMemory: false, Running: false, Going: false }; asked++)
        {
            // Something killed it. The container tool can end the command before it notes that the memory limit was the reason, or before it
            // has removed a container that another caller stopped, so it gets a moment to say which.
            await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
            state = await StateAsync(container).ConfigureAwait(false);
        }

        if (state is null || state.Running || (state.Going && !killed))
        {
            throw new SandboxOutcomeUnknownException($"Command '{command.Name}' was started, and the container tool does not say how it ended.");
        }

        if (!state.Started)
        {
            throw new SandboxException($"Command '{command.Name}' could not be started: {(state.Error.Length > 0 ? state.Error : "the container tool gave no reason")}");
        }

        if (killed)
        {
            return new SandboxResult(SandboxOutcome.Stopped, null, watch.Elapsed, output.ToString());
        }

        return state is { OutOfMemory: true, ExitCode: KilledExitCode }
            ? new SandboxResult(SandboxOutcome.OutOfMemory, null, watch.Elapsed, output.ToString())
            : new SandboxResult(SandboxOutcome.Exited, state.ExitCode, watch.Elapsed, output.ToString());
    }

    /// <summary>True when the command was still running and is now dead; false when it had ended by itself.</summary>
    private async Task<bool> KillAsync(string container)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if ((await AskAboutStartedAsync(["kill", "--signal", "KILL", container]).ConfigureAwait(false)).Ok)
            {
                return true;
            }

            if (await StateAsync(container).ConfigureAwait(false) is { Running: false })
            {
                return false;
            }
        }

        throw new SandboxOutcomeUnknownException("A command passed its time limit, and the container tool could not stop it.");
    }

    /// <summary>Asks about a command that may have started. When there is no answer, nobody may conclude that nothing ran.</summary>
    private async Task<HostResult> AskAboutStartedAsync(IReadOnlyList<string> arguments)
    {
        try
        {
            return await ToolAsync(arguments, Short, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SandboxException ex)
        {
            throw new SandboxOutcomeUnknownException("A command was started, and the container tool does not answer: " + ex.Message, ex);
        }
    }

    /// <summary><see cref="Going"/>: somebody is removing the container.</summary>
    private sealed record ContainerState(bool Running, bool Started, bool Going, int ExitCode, bool OutOfMemory, string Error);

    private async Task<ContainerState?> StateAsync(string container)
    {
        var asked = await AskAboutStartedAsync(["container", "inspect", "--format", "{{json .State}}", container]).ConfigureAwait(false);
        if (!asked.Ok)
        {
            return null;
        }

        using var parsed = JsonDocument.Parse(asked.Output);
        var state = parsed.RootElement;
        return new ContainerState(
            state.GetProperty("Running").GetBoolean(),
            state.GetProperty("Status").GetString() != "created" && !state.GetProperty("StartedAt").GetString()!.StartsWith("0001-", StringComparison.Ordinal),
            state.GetProperty("Status").GetString() is "removing" or "dead",
            state.GetProperty("ExitCode").GetInt32(),
            state.GetProperty("OOMKilled").GetBoolean(),
            state.GetProperty("Error").GetString() ?? "");
    }

    private async Task CheckEngineAsync(bool allowRootEngine, CancellationToken cancellationToken)
    {
        HostResult asked;
        try
        {
            asked = await ToolAsync(["info", "--format", "{{json .}}"], TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxException ex)
        {
            throw new SandboxException("Running commands needs Docker, and it does not answer. On your own machine, start Docker Desktop. " + ex.Message, ex);
        }

        // The tool prints its own details even when the engine is not there.
        using var parsed = Parse(asked.Output);
        if (!asked.Ok || parsed is null || !parsed.RootElement.TryGetProperty("OSType", out var system) || system.GetString() is not { Length: > 0 } kind)
        {
            throw new SandboxException("Running commands needs Docker, and it does not answer. On your own machine, start Docker Desktop. Docker said: " + asked.Why);
        }

        var info = parsed.RootElement;
        if (kind != "linux")
        {
            throw new SandboxException("Commands run in Linux containers. Switch Docker to Linux containers.");
        }

        foreach (var (limit, spoken) in new[] { ("MemoryLimit", "memory"), ("PidsLimit", "process"), ("CpuCfsQuota", "CPU") })
        {
            if (!info.TryGetProperty(limit, out var supported) || supported.ValueKind != JsonValueKind.True)
            {
                throw new SandboxException($"This Docker cannot enforce a {spoken} limit, so commands are refused.");
            }
        }

        var security = info.TryGetProperty("SecurityOptions", out var options) && options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().Select(option => option.GetString() ?? "").ToArray()
            : [];
        if (!security.Any(option => option.StartsWith("name=seccomp", StringComparison.Ordinal) && !option.Contains("unconfined", StringComparison.Ordinal)))
        {
            throw new SandboxException("This Docker runs containers without its system call filter (seccomp), so commands are refused.");
        }

        var rootless = security.Any(option => option.StartsWith("name=rootless", StringComparison.Ordinal));
        var ownMachine = _settings.Mode == SandboxMode.Personal
            && info.TryGetProperty("OperatingSystem", out var product) && product.GetString() == "Docker Desktop";
        if (!rootless && !ownMachine && !allowRootEngine)
        {
            throw new SandboxException(_settings.Mode == SandboxMode.Server
                ? "This Docker runs as root. Whoever can use it is root on the server, so commands are refused (ADR-0058, decision 14)."
                : "This Docker runs as root directly on this machine, so commands are refused. Use Docker Desktop, whose own virtual machine is the boundary (ADR-0058, decision 14).");
        }

        if (_settings.Mode == SandboxMode.Server
            && !(info.TryGetProperty("Runtimes", out var runtimes) && runtimes.ValueKind == JsonValueKind.Object && runtimes.TryGetProperty("runsc", out _)))
        {
            throw new SandboxException("On a server commands run under gVisor, and this Docker has no 'runsc' runtime. They are refused; there is no fallback to a weaker one (ADR-0058, decision 12).");
        }
    }

    private static JsonDocument? Parse(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Fills a small workspace past its limit. If that works, no limit can be trusted, and nothing starts (decision 16).</summary>
    private async Task ProveDiskLimitAsync(CancellationToken cancellationToken)
    {
        var name = "aos-probe-" + Guid.NewGuid().ToString("n");
        try
        {
            string said;
            try
            {
                await CreateDiskAsync(name, ["--label", Deadline(TimeSpan.FromHours(1))], MinDiskBytes, 64, cancellationToken).ConfigureAwait(false);
                var disk = await AttachAsync(name, cancellationToken).ConfigureAwait(false) ?? throw new SandboxException("the disk was not found after it was made");
                var twice = (MinDiskBytes * 2 / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
                var tried = await MustAsync(
                    ["run", "--rm", .. Closed(256L * 1024 * 1024, 1), "--mount", WorkspaceMount(disk.Device), "--entrypoint", "sh", WorkspaceDisk.HelperImage, "-c", Script(WorkspaceDisk.Probe), "aos", twice],
                    "the test disk could not be used", cancellationToken).ConfigureAwait(false);
                said = tried.Output.Trim();
            }
            catch (SandboxException ex)
            {
                throw new SandboxException("A workspace's disk limit cannot be enforced here, so commands are refused: " + ex.Message, ex);
            }

            if (said != "enforced")
            {
                throw new SandboxException($"A workspace's disk limit does not hold here ({said}), so commands are refused.");
            }
        }
        finally
        {
            await DiscardAsync(name).ConfigureAwait(false);
        }
    }

    /// <summary>Makes sure an image is here, pulling it once by its digest. An image that brings writable volumes of its own is refused: they would have no limit.</summary>
    private async Task EnsureImageAsync(string image, CancellationToken cancellationToken)
    {
        if (_checkedImages.ContainsKey(image))
        {
            return;
        }

        string[] inspect = ["image", "inspect", "--format", "{{json .Config.Volumes}}", image];
        var found = await ToolAsync(inspect, Short, cancellationToken).ConfigureAwait(false);
        if (!found.Ok)
        {
            _say($"downloading the image {image}");
            var pulled = await ToolAsync(["pull", "--quiet", image], PullTime, cancellationToken).ConfigureAwait(false);
            if (!pulled.Ok)
            {
                throw new SandboxException($"The image '{image}' could not be downloaded: {pulled.Why}");
            }

            found = await MustAsync(inspect, $"The image '{image}' could not be read", cancellationToken).ConfigureAwait(false);
        }

        if (found.Output.Trim() is not ("null" or "{}" or ""))
        {
            throw new SandboxException($"The image '{image}' brings writable volumes of its own, which no disk limit covers, so it is refused.");
        }

        _checkedImages[image] = true;
    }

    private sealed record Disk(string Device, bool Ready);

    /// <summary>The workspace's disk, attached; null when the execution has none.</summary>
    private async Task<Disk?> AttachAsync(string name, CancellationToken cancellationToken)
    {
        if (!(await ToolAsync(["volume", "inspect", "--format", "{{.Name}}", name], Short, cancellationToken).ConfigureAwait(false)).Ok)
        {
            return null;
        }

        var attached = await HelperAsync(name, WorkspaceDisk.Attach, [ImageFile(name)], loop: true, "The workspace's disk could not be attached", cancellationToken).ConfigureAwait(false);
        return attached.Output.Trim().Split(' ') is ["ready" or "empty", ['/', 'd', 'e', 'v', '/', 'l', 'o', 'o', 'p', ..] device] and [var state, _]
            ? new Disk(device, state == "ready")
            : null;
    }

    private async Task<Disk> MakeAsync(SandboxScope scope, SandboxWorkspace workspace, string name, CancellationToken cancellationToken)
    {
        _copy.Check(workspace);
        if (workspace.DiskBytes < MinDiskBytes)
        {
            throw new SandboxException($"Workspace '{workspace.Name}' needs a disk limit of at least {MinDiskBytes / (1024 * 1024)} MB.");
        }

        // What an earlier host left half made is thrown away; it was never used.
        await DeleteAsync(name, cancellationToken).ConfigureAwait(false);
        var made = false;
        try
        {
            await CreateDiskAsync(name, ["--label", "aos.execution=" + ExecutionId(scope), "--label", Deadline(LongestKept)], workspace.DiskBytes, workspace.MaxFiles, cancellationToken).ConfigureAwait(false);
            var disk = await AttachAsync(name, cancellationToken).ConfigureAwait(false) ?? throw new SandboxException("The workspace's disk was not found after it was made.");
            CopyReport? report = null;
            SandboxException? refused = null;
            Exception? broken = null;
            var filled = await ToolAsync(
                ["run", "--rm", "--interactive", .. Closed(512L * 1024 * 1024, 1), "--mount", WorkspaceMount(disk.Device), "--entrypoint", "sh", WorkspaceDisk.HelperImage, "-c", Script(WorkspaceDisk.Fill)],
                CopyTime, cancellationToken,
                async (stream, token) =>
                {
                    try
                    {
                        report = await _copy.WriteAsync(workspace, stream, token).ConfigureAwait(false);
                    }
                    catch (SandboxException ex)
                    {
                        refused = ex;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A file that cannot be read, or a disk that is full: then the other side says why.
                        broken = ex;
                    }
                }).ConfigureAwait(false);
            if (refused is not null)
            {
                throw refused;
            }

            if (!filled.Ok || report is null)
            {
                throw new SandboxException($"Workspace '{workspace.Name}' could not be copied into its disk of {workspace.DiskBytes / (1024 * 1024)} MB: {(filled.Ok ? broken?.Message : filled.Why)}");
            }

            await HelperAsync(name, "touch /disk/ready", [], loop: false, "The workspace could not be marked as ready", cancellationToken).ConfigureAwait(false);
            made = true;
            Tell(workspace, report);
            return disk with { Ready = true };
        }
        finally
        {
            if (!made)
            {
                await DiscardAsync(name).ConfigureAwait(false);
            }
        }
    }

    private void Tell(SandboxWorkspace workspace, CopyReport report)
    {
        _say($"workspace '{workspace.Name}': copied {report.Files} files");
        if (report.Denied.Count > 0)
        {
            var shown = string.Join(", ", report.Denied.Take(10).Select(path => new string([.. path.Select(character => char.IsControl(character) ? '?' : character)])));
            _say($"workspace '{workspace.Name}': left out {report.Denied.Count} files that may hold secrets: {shown}{(report.Denied.Count > 10 ? ", …" : "")}. Name a file under \"keep\" in the sandbox settings to copy it");
        }

        if (report.LinksSkipped > 0)
        {
            _say($"workspace '{workspace.Name}': left out {report.LinksSkipped} links");
        }
    }

    private async Task CreateDiskAsync(string name, IReadOnlyList<string> labels, long bytes, long files, CancellationToken cancellationToken)
    {
        await MustAsync(["volume", "create", "--label", "aos.sandbox=workspace", .. labels, name], "A volume could not be made", cancellationToken).ConfigureAwait(false);
        await HelperAsync(
            name, WorkspaceDisk.Create,
            [ImageFile(name), bytes.ToString(CultureInfo.InvariantCulture), Math.Max(files + 16, 64).ToString(CultureInfo.InvariantCulture)],
            loop: false, "The workspace's disk could not be made", cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        if (!(await ToolAsync(["volume", "inspect", "--format", "{{.Name}}", name], Short, cancellationToken).ConfigureAwait(false)).Ok)
        {
            return;
        }

        await HelperAsync(name, WorkspaceDisk.Detach, [ImageFile(name)], loop: true, "The workspace's disk could not be detached", cancellationToken).ConfigureAwait(false);
        await MustAsync(["volume", "rm", name], "A workspace could not be deleted", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes what is of no use any more. A failure is told, and does not hide the reason it became useless.</summary>
    private async Task DiscardAsync(string name)
    {
        try
        {
            await DeleteAsync(name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SandboxException ex)
        {
            _say($"the volume {name} could not be deleted: {ex.Message}");
        }
    }

    /// <summary>A shell reads a carriage return as part of a word, and a checkout on Windows may put them in this source file.</summary>
    private static string Script(string script) => script.ReplaceLineEndings("\n");

    /// <summary>
    /// Runs one of the runtime's own scripts on a workspace's volume. Attaching a disk needs the right to manage loop devices, which is given
    /// to this container alone, for this script, without a network. No file of the workspace is opened here.
    /// </summary>
    private Task<HostResult> HelperAsync(
        string volume, string script, IReadOnlyList<string> arguments, bool loop, string problem, CancellationToken cancellationToken)
    {
        List<string> run =
        [
            "run", "--rm", "--pull", "never", "--network", "none", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--pids-limit", "64", "--memory", "268435456", "--log-driver", "none",
        ];
        if (loop)
        {
            run.AddRange(["--cap-add", "SYS_ADMIN", "--cap-add", "MKNOD", "--device", "/dev/loop-control", "--device-cgroup-rule", "b 7:* rmw"]);
        }

        run.AddRange(["--mount", $"type=volume,src={volume},dst=/disk", "--entrypoint", "sh", WorkspaceDisk.HelperImage, "-c", Script(script), "aos", .. arguments]);
        return MustAsync(run, problem, cancellationToken);
    }

    private static string Deadline(TimeSpan fromNow) =>
        "aos.deadline=" + (DateTimeOffset.UtcNow + fromNow).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Removes what a host that died left behind and nobody can want any more: a container past its time, and a workspace of an execution
    /// that nobody resumed in the longest time a deployment may keep one (decision 15).
    /// </summary>
    private async Task RemoveOverdueAsync(CancellationToken cancellationToken)
    {
        var listed = await MustAsync(
            ["ps", "--all", "--no-trunc", "--filter", "label=aos.sandbox=run", "--format", "{{.ID}} {{.Label \"aos.deadline\"}}"], "Old containers could not be listed", cancellationToken).ConfigureAwait(false);
        foreach (var id in Overdue(listed.Output))
        {
            await RemoveContainerAsync(id).ConfigureAwait(false);
        }

        listed = await MustAsync(
            ["volume", "ls", "--filter", "label=aos.sandbox=workspace", "--format", "{{.Name}} {{.Label \"aos.deadline\"}}"], "Old workspaces could not be listed", cancellationToken).ConfigureAwait(false);
        foreach (var name in Overdue(listed.Output))
        {
            await DiscardAsync(name).ConfigureAwait(false);
        }
    }

    private static IEnumerable<string> Overdue(string listed)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Lines(listed)
            .Select(line => line.Split(' '))
            .Where(parts => parts.Length == 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var due) && due < now)
            .Select(parts => parts[0]);
    }

    private async Task RemoveContainersAsync(IReadOnlyList<string> filters, CancellationToken cancellationToken)
    {
        var listed = await MustAsync(
            ["ps", "--all", "--quiet", "--no-trunc", "--filter", "label=aos.sandbox=run", .. filters.SelectMany(filter => new[] { "--filter", filter })],
            "Running commands could not be listed", cancellationToken).ConfigureAwait(false);
        foreach (var id in Lines(listed.Output))
        {
            await MustAsync(["rm", "--force", "--volumes", id], "A command left running could not be stopped", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RemoveContainerAsync(string container)
    {
        try
        {
            await _tool.RunAsync(["rm", "--force", "--volumes", container], Short).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or Win32Exception or IOException)
        {
            _say($"the container {container} could not be removed: {ex.Message}");
        }
    }

    private async Task<HostResult> MustAsync(IReadOnlyList<string> arguments, string problem, CancellationToken cancellationToken)
    {
        var result = await ToolAsync(arguments, Short, cancellationToken).ConfigureAwait(false);
        return result.Ok ? result : throw new SandboxException($"{problem}: {result.Why}");
    }

    private async Task<HostResult> ToolAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken, Func<Stream, CancellationToken, Task>? input = null)
    {
        try
        {
            return await _tool.RunAsync(arguments, timeout, input, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new SandboxException("Docker was not found on this machine.", ex);
        }
        catch (TimeoutException ex)
        {
            throw new SandboxException("Docker did not answer in time: " + ex.Message, ex);
        }
    }

    /// <summary>Checks what the application asks for against what the deployment allows, and finds the workspace's volume name.</summary>
    private (SandboxWorkspace Workspace, string Name) Resolve(SandboxScope scope, SandboxWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(workspace);
        if (!SandboxSettings.IsPinned(workspace.Image))
        {
            throw new SandboxException($"Workspace '{workspace.Name}' names no image pinned by its digest, so its commands have nothing to run in.");
        }

        if (!_settings.Images.Contains(workspace.Image, StringComparer.Ordinal))
        {
            throw new SandboxException($"The image '{workspace.Image}' of workspace '{workspace.Name}' is not on the list of images this deployment allows.");
        }

        if (workspace.Source == WorkspaceSourceKind.Folder)
        {
            var folder = Path.GetFullPath(workspace.Location, _applicationFolder);
            if (!_settings.Folders.Select(allowed => Path.GetFullPath(allowed, _applicationFolder)).Prepend(_applicationFolder).Any(allowed => IsWithin(folder, allowed)))
            {
                throw new SandboxException($"Workspace '{workspace.Name}' copies the folder '{folder}', which is outside the application's own folder. Name it under \"folders\" in the sandbox settings to allow it.");
            }

            workspace = workspace with { Location = folder };
        }

        return (workspace, "aos-ws-" + Hash(scope.Tenant, scope.Execution, workspace.Name));
    }

    private static bool IsWithin(string folder, string allowed)
    {
        var relative = Path.GetRelativePath(allowed, folder);
        return relative == "." || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private static string ImageFile(string name) => name + ".img";

    private static string ExecutionId(SandboxScope scope) => Hash(scope.Tenant, scope.Execution);

    private static string CallId(SandboxScope scope, string callKey) => Hash(scope.Tenant, scope.Execution, callKey);

    /// <summary>A name made of ids that may hold any character. Each part's length goes in, so two different lists never give one name.</summary>
    private static string Hash(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(parts.Select(part => part.Length.ToString(CultureInfo.InvariantCulture) + ":" + part)))))[..32];

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
