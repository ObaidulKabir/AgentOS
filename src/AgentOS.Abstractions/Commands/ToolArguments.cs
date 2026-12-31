using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentOS.Abstractions;

/// <summary>
/// The arguments of one tool call as they are admitted, shown to an approver and sent (ADR-0064, point 2): one plain JSON object. The
/// model's own text is read once, here, so that nothing reads it a second time in another way.
/// </summary>
public static class ToolArguments
{
    /// <summary>The longest text of arguments that a call may carry.</summary>
    public const int MaxChars = 65_536;

    private static readonly JsonWriterOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Writes <paramref name="text"/> back as one JSON object without spaces. Characters that a reader cannot see are written as codes, which
    /// mean the same in JSON. False when it is not an object, names a member twice at any depth, or is too long; <paramref name="problem"/>
    /// says which and never repeats the text.
    /// </summary>
    public static bool TryRead(string? text, out string json, out string problem)
    {
        json = "";
        problem = $"The arguments are longer than {MaxChars.ToString(CultureInfo.InvariantCulture)} characters.";
        if (text is { Length: > MaxChars })
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text ?? "");
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                problem = "The arguments are not a JSON object.";
                return false;
            }

            if (NamesAMemberTwice(document.RootElement))
            {
                problem = "The arguments name the same member twice, so two readers could see different values.";
                return false;
            }

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, Plain))
            {
                document.RootElement.WriteTo(writer);
            }

            var plain = ShowHidden(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
            if (plain.Length > MaxChars)
            {
                return false;
            }

            (json, problem) = (plain, "");
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // The last two are text that is not valid Unicode, such as half of a surrogate pair.
            problem = "The arguments are not a JSON object.";
            return false;
        }
    }

    /// <summary>
    /// JSON text with every character that is invisible, or changes the reading direction, written as a code, so that one text cannot look
    /// like another (ADR-0064, point 6). Letters of every language stay as they are.
    /// </summary>
    public static string ShowHidden(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var shown = new StringBuilder(json.Length);
        Span<char> units = stackalloc char[2];
        foreach (var rune in json.EnumerateRunes())
        {
            var count = rune.EncodeToUtf16(units);
            foreach (var unit in units[..count])
            {
                if (IsHidden(rune))
                {
                    shown.Append("\\u").Append(((int)unit).ToString("x4", CultureInfo.InvariantCulture));
                }
                else
                {
                    shown.Append(unit);
                }
            }
        }

        return shown.ToString();
    }

    private static bool IsHidden(Rune rune) =>
        Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator => true,
            UnicodeCategory.SpaceSeparator => rune.Value != ' ',
            // Letters and marks that Unicode says are drawn as nothing: joiners, fillers, variation selectors and the empty Braille cell.
            _ => rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2800 or 0x3164
                or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF),
        };

    private static bool NamesAMemberTwice(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in element.EnumerateObject())
                {
                    if (!names.Add(member.Name) || NamesAMemberTwice(member.Value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (NamesAMemberTwice(item))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }
}
