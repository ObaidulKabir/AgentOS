using System.Globalization;
using System.Numerics;
using System.Text;

namespace AgentOS.Language.Results;

/// <summary>
/// Writes and reads the parts of JSON whose exact text matters. A published result is hashed, so its text must not depend on the version
/// of a library: the .NET encoders, for example, escape characters by the Unicode tables they were built with.
/// </summary>
internal static class JsonText
{
    /// <summary>How much of a model's own text a message repeats.</summary>
    public const int QuotedLength = 40;

    /// <summary>A JSON string. Only what JSON requires is escaped, in the way of RFC 8785.</summary>
    public static string String(string text)
    {
        var json = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            Append(json, c);
        }

        return json.Append('"').ToString();
    }

    /// <summary>A JSON object from members that are JSON already.</summary>
    public static string Object(IEnumerable<(string Name, string Json)> members) =>
        "{" + string.Join(',', members.Select(member => String(member.Name) + ":" + member.Json)) + "}";

    public static string Array(IEnumerable<string> items) => "[" + string.Join(',', items) + "]";

    /// <summary>A model's text for a message: the start of it, in quotation marks, on one line.</summary>
    public static string Quoted(string text)
    {
        var length = Math.Min(text.Length, QuotedLength);
        if (length < text.Length && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        var quoted = new StringBuilder("\"");
        foreach (var c in text.AsSpan(0, length))
        {
            if (c is '\u2028' or '\u2029' || (c >= 0x7F && char.IsControl(c)))
            {
                quoted.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                Append(quoted, c);
            }
        }

        return quoted.Append(length < text.Length ? "…\"" : "\"").ToString();
    }

    public static string Number(decimal number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a JSON number exactly, with the decimals it was written with: <c>0.10</c> stays <c>0.10</c>. A number that a
    /// <see cref="decimal"/> cannot hold exactly is refused, never rounded.
    /// </summary>
    public static bool TryNumber(string raw, out decimal number)
    {
        number = 0;
        var negative = raw.StartsWith('-');
        var text = negative ? raw[1..] : raw;
        var exponent = 0;
        var tooBig = false;
        if (text.IndexOfAny(['e', 'E']) is var e and >= 0)
        {
            tooBig = !int.TryParse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                || exponent is > 100 or < -100;
            text = text[..e];
        }

        var point = text.IndexOf('.', StringComparison.Ordinal);
        var scale = point < 0 ? 0 : text.Length - point - 1;
        var digits = (point < 0 ? text : text.Remove(point, 1)).TrimStart('0');
        if (digits.Trim('0').Length == 0)
        {
            number = new decimal(0, 0, 0, false, (byte)Math.Clamp(tooBig ? 0 : scale - exponent, 0, 28));
            return true;
        }

        if (tooBig)
        {
            return false;
        }

        scale -= exponent;
        if (scale > 28)
        {
            var spare = Math.Min(scale - 28, digits.Length - digits.AsSpan().TrimEnd('0').Length);
            digits = digits[..^spare];
            scale -= spare;
        }

        if (scale > 28 || digits.Length > 29)
        {
            return false;
        }

        var unscaled = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        if (scale < 0)
        {
            unscaled *= BigInteger.Pow(10, -scale);
            scale = 0;
        }

        if (unscaled >= BigInteger.One << 96)
        {
            return false;
        }

        var part = BigInteger.One << 32;
        number = new decimal(
            unchecked((int)(uint)(unscaled % part)), unchecked((int)(uint)(unscaled / part % part)), unchecked((int)(uint)(unscaled / part / part)),
            negative, (byte)scale);
        return true;
    }

    private static void Append(StringBuilder json, char c)
    {
        switch (c)
        {
            case '"': json.Append("\\\""); break;
            case '\\': json.Append("\\\\"); break;
            case '\b': json.Append("\\b"); break;
            case '\f': json.Append("\\f"); break;
            case '\n': json.Append("\\n"); break;
            case '\r': json.Append("\\r"); break;
            case '\t': json.Append("\\t"); break;
            case < ' ': json.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"); break;
            default: json.Append(c); break;
        }
    }
}
