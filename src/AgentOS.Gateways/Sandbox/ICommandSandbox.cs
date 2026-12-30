namespace AgentOS.Gateways.Sandbox;

/// <summary>Whose workspace a command runs in. A workspace belongs to one execution and is never shared (ADR-0058, decision 2).</summary>
public sealed record SandboxScope(string Tenant, string Execution);

/// <summary>Where a workspace's first content comes from.</summary>
public enum WorkspaceSourceKind
{
    Folder,
    Git,
}

/// <summary>A declared workspace: where its copy comes from, the image its commands run in, and its limits (ADR-0058, decisions 2 and 6).</summary>
public sealed record SandboxWorkspace(
    string Name, WorkspaceSourceKind Source, string Location, string? Commit, string? Image, long MemoryBytes, long DiskBytes, long MaxFiles);

/// <summary>One command, ready to run: its program and arguments as a list, never a shell string, and its limits (ADR-0058, decisions 4 and 6).</summary>
public sealed record SandboxCommand(
    string Name, SandboxWorkspace Workspace, IReadOnlyList<string> Arguments, TimeSpan Timeout, decimal Cpus, long MemoryBytes, int OutputChars);

/// <summary>How a command that started came to its end.</summary>
public enum SandboxOutcome
{
    /// <summary>The program ended by itself, with an exit code.</summary>
    Exited,

    /// <summary>It passed its time limit and was killed.</summary>
    Stopped,

    /// <summary>
    /// It passed its memory limit and was killed. A container tool does not always say so: then it is <see cref="Exited"/> with exit code 137.
    /// </summary>
    OutOfMemory,
}

/// <summary>How a command ended, its exit code when it ended by itself, and its cut output.</summary>
public sealed record SandboxResult(SandboxOutcome Outcome, int? ExitCode, TimeSpan Duration, string Output);

/// <summary>The sandbox refused a command, or could not start it. Nothing ran.</summary>
public sealed class SandboxException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A command started, and how it ended cannot be told. It must not be run again on its own.</summary>
public sealed class SandboxOutcomeUnknownException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Runs declared commands away from the host (ADR-0058, decision 1). The runtime owns it; agent code never reaches it. A container, a
/// micro-VM and a remote sandbox are implementations of this port, so adding one changes neither the kernel nor AOL.
/// </summary>
public interface ICommandSandbox
{
    /// <summary>Makes the execution's copy of a workspace if it has none. A later call changes nothing.</summary>
    Task OpenAsync(SandboxScope scope, SandboxWorkspace workspace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one command to its end or its time limit. Cancelling kills it. <paramref name="workspaceUsed"/> says that an earlier command ran
    /// in this workspace, so a workspace that has gone missing is refused instead of being replaced by a fresh copy.
    /// </summary>
    /// <exception cref="SandboxException">It did not start.</exception>
    /// <exception cref="SandboxOutcomeUnknownException">It started, and its end is not known.</exception>
    Task<SandboxResult> RunAsync(SandboxScope scope, string callKey, SandboxCommand command, bool workspaceUsed, CancellationToken cancellationToken = default);

    /// <summary>Kills what an earlier host left running for this call, if anything.</summary>
    Task StopAsync(SandboxScope scope, string callKey, CancellationToken cancellationToken = default);

    /// <summary>Deletes the execution's workspaces and kills anything still running in them.</summary>
    Task CloseAsync(SandboxScope scope, CancellationToken cancellationToken = default);
}
