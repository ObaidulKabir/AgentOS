using System.Text;

namespace AgentOS.Cli;

/// <summary>
/// Reads an application input file for <c>aos run --local --input-file</c> as strict UTF-8,
/// stripping a leading UTF-8 byte order mark while preserving all line endings and characters.
/// </summary>
internal static class InputFileReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryRead(string path, TextWriter stderr, out string content, out int exitCode)
    {
        content = "";
        exitCode = 0;

        if (Directory.Exists(path))
        {
            stderr.WriteLine($"aos: {path}: is a directory, not a file");
            exitCode = 3;
            return false;
        }

        if (!File.Exists(path))
        {
            stderr.WriteLine($"aos: file not found: {path}");
            exitCode = 3;
            return false;
        }

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"aos: {path}: {ex.Message}");
            exitCode = 3;
            return false;
        }

        ReadOnlySpan<byte> bytes = raw;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        try
        {
            content = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException ex)
        {
            stderr.WriteLine($"aos: {path}: file is not valid UTF-8 ({ex.Message})");
            exitCode = 2;
            return false;
        }
    }
}
