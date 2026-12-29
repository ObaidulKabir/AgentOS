using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentOS.Agent.Sandbox;

/// <summary>What a program the runtime itself ran on the host gave back.</summary>
internal sealed record HostResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;

    /// <summary>The last line it wrote as an error, short enough for a message.</summary>
    public string Why
    {
        get
        {
            var line = (Error.Trim().Length > 0 ? Error : Output).Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
            return line.Length == 0 ? $"it ended with exit code {ExitCode}" : line.Length > 400 ? line[..400] + "…" : line;
        }
    }
}

/// <summary>The container tool's command line. A port of its own, so the backend's arguments can be checked without a container tool.</summary>
internal interface IContainerTool
{
    /// <summary>Runs the tool. <paramref name="input"/> writes its standard input; <paramref name="output"/>, when given, takes what it prints instead of the result.</summary>
    Task<HostResult> RunAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, Func<Stream, CancellationToken, Task>? input = null, CutOutput? output = null,
        CancellationToken cancellationToken = default);
}

internal sealed class ContainerTool(string program) : IContainerTool
{
    public Task<HostResult> RunAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, Func<Stream, CancellationToken, Task>? input = null, CutOutput? output = null,
        CancellationToken cancellationToken = default) =>
        HostProcess.RunAsync(program, arguments, timeout, input: input, output: output, cancellationToken: cancellationToken);
}

/// <summary>Starts a program on the host with an argument list, never through a shell.</summary>
internal static class HostProcess
{
    /// <summary>The most a program's own answer may hold; the runtime asks only short questions.</summary>
    private const int MaxAnswerChars = 64 * 1024 * 1024;

    /// <exception cref="TimeoutException">It did not finish in <paramref name="timeout"/>, and was ended.</exception>
    /// <exception cref="Win32Exception">The program is not installed.</exception>
    public static async Task<HostResult> RunAsync(
        string program, IReadOnlyList<string> arguments, TimeSpan timeout, string? folder = null,
        IReadOnlyDictionary<string, string?>? environment = null, Func<Stream, CancellationToken, Task>? input = null, CutOutput? output = null,
        Func<Stream, CancellationToken, Task>? readOutput = null, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(Find(program))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = folder ?? "",
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                info.Environment.Remove(name);
            }
            else
            {
                info.Environment[name] = value;
            }
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"'{program}' did not start.");
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(timeout);
        try
        {
            var writing = WriteAsync(process, input, ending.Token);
            var reading = readOutput is null ? ReadAsync(process.StandardOutput, output, ending.Token) : ReadRawAsync(process, readOutput, ending.Token);
            var errors = ReadAsync(process.StandardError, output, ending.Token);
            await Task.WhenAll(writing, reading, errors).ConfigureAwait(false);
            await process.WaitForExitAsync(ending.Token).ConfigureAwait(false);
            return new HostResult(process.ExitCode, await reading.ConfigureAwait(false), await errors.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"'{program} {arguments.FirstOrDefault()}' did not finish in {timeout.TotalSeconds:0} s.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It ended by itself in between.
                }
            }
        }
    }

    /// <summary>
    /// The program's full path, from the PATH only. Windows would look in the current folder first, and that may be the very project whose
    /// files are not trusted.
    /// </summary>
    internal static string Find(string program)
    {
        var name = OperatingSystem.IsWindows() ? program + ".exe" : program;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(folder => folder.Trim().Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, name))
            .FirstOrDefault(File.Exists)
            ?? throw new Win32Exception(2, $"'{program}' was not found on the PATH.");
    }

    private static async Task WriteAsync(Process process, Func<Stream, CancellationToken, Task>? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null)
            {
                await input(process.StandardInput.BaseStream, cancellationToken).ConfigureAwait(false);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The program stopped reading; its exit code says why.
        }
    }

    private static async Task<string> ReadRawAsync(Process process, Func<Stream, CancellationToken, Task> read, CancellationToken cancellationToken)
    {
        await read(process.StandardOutput.BaseStream, cancellationToken).ConfigureAwait(false);
        await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
        return "";
    }

    private static async Task<string> ReadAsync(StreamReader reader, CutOutput? output, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output is not null)
            {
                output.Add(buffer.AsSpan(0, read));
            }
            else if (text.Length < MaxAnswerChars)
            {
                text.Append(buffer, 0, read);
            }
        }

        return text.ToString();
    }
}
