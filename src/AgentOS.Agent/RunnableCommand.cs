using AgentOS.Gateways.Sandbox;
using AgentOS.Kernel.Admission;

namespace AgentOS.Agent;

/// <summary>What a command gets when the application does not say (ADR-0058, decision 6).</summary>
public static class CommandDefaults
{
    public const long MemoryBytes = 2L * 1024 * 1024 * 1024;
    public const long DiskBytes = 5L * 1024 * 1024 * 1024;
    public const long Files = 100_000;
    public const decimal Cpus = 2m;
    public const int OutputChars = 16_000;

    /// <summary>Less than this could not hold the start, the end and the note between them.</summary>
    public const int MinOutputChars = 256;

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
}

/// <summary>A declared command with its workspace and the limits it runs under.</summary>
public sealed record RunnableCommand(
    string Name,
    SandboxWorkspace Workspace,
    IReadOnlyList<DeclaredCommandArgument> Arguments,
    IReadOnlyList<DeclaredCommandParameter> Parameters,
    TimeSpan Timeout,
    decimal Cpus,
    long MemoryBytes,
    int OutputChars)
{
    /// <summary>The command with the model's values in place. Each value is one argument, so it can never become a second one or a shell's syntax.</summary>
    public SandboxCommand With(IReadOnlyDictionary<string, string> values) => new(
        Name, Workspace, Arguments.Select(argument => argument.IsParameter ? values[argument.Value] : argument.Value).ToArray(), Timeout, Cpus, MemoryBytes, OutputChars);
}
