using System.Globalization;
using System.Text;

namespace AgentOS.Agent.Sandbox;

/// <summary>
/// Keeps the start and the end of a command's output, up to a limit, however much it writes (ADR-0058, decision 8). What it holds never
/// grows past the limit, so a command cannot use up the host's memory by printing.
/// </summary>
internal sealed class CutOutput
{
    /// <summary>Room for the line that says how much was cut.</summary>
    private const int NoteChars = 64;

    private readonly object _gate = new();
    private readonly int _limit;
    private readonly int _headSize;
    private readonly StringBuilder _head = new();
    private readonly char[] _tail;
    private int _tailStart;
    private int _tailCount;
    private long _total;

    public CutOutput(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, NoteChars * 2);
        _limit = limit;
        _headSize = limit / 2;
        _tail = new char[limit - _headSize];
    }

    public void Add(ReadOnlySpan<char> text)
    {
        lock (_gate)
        {
            _total += text.Length;
            var toHead = Math.Min(_headSize - _head.Length, text.Length);
            if (toHead > 0)
            {
                _head.Append(text[..toHead]);
                text = text[toHead..];
            }

            foreach (var character in text)
            {
                _tail[(_tailStart + _tailCount) % _tail.Length] = character;
                if (_tailCount < _tail.Length)
                {
                    _tailCount++;
                }
                else
                {
                    _tailStart = (_tailStart + 1) % _tail.Length;
                }
            }
        }
    }

    public override string ToString()
    {
        lock (_gate)
        {
            var tail = new StringBuilder(_tailCount);
            for (var index = 0; index < _tailCount; index++)
            {
                tail.Append(_tail[(_tailStart + index) % _tail.Length]);
            }

            if (_total <= _limit)
            {
                return Clean(_head.ToString() + tail);
            }

            // The note takes its room from the end part, so the whole stays within the limit.
            var kept = tail.ToString(NoteChars, tail.Length - NoteChars);
            var cut = _total - _head.Length - kept.Length;
            return Clean(_head.ToString()) + $"\n[... {cut.ToString(CultureInfo.InvariantCulture)} characters cut ...]\n" + Clean(kept);
        }
    }

    /// <summary>Text the journal can store and a terminal can show: no control characters but line breaks and tabs, and no half of a character pair.</summary>
    private static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\r')
            {
                if (index + 1 >= text.Length || text[index + 1] != '\n')
                {
                    clean.Append('\n');
                }
            }
            else if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                clean.Append(character).Append(text[++index]);
            }
            else if (char.IsSurrogate(character))
            {
                clean.Append('\uFFFD');
            }
            else if (!char.IsControl(character) || character is '\n' or '\t')
            {
                clean.Append(character);
            }
        }

        return clean.ToString();
    }
}
