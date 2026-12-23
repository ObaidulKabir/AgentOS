using System.Runtime.CompilerServices;
using System.Text;

namespace AgentOS.Gateways.Inference;

/// <summary>One server-sent event: its <c>event:</c> name, or null, and its <c>data:</c> lines joined by line feeds.</summary>
internal readonly record struct ServerSentEvent(string? Name, string Data);

/// <summary>
/// Reads a <c>text/event-stream</c> body (ADR-0057, decision 2). Comment lines (<c>:</c>, which OpenRouter sends while a model thinks),
/// <c>id:</c> and <c>retry:</c> are skipped. An event is dispatched at a blank line, or at the end of the body if it has data.
/// </summary>
internal static class ServerSentEvents
{
    /// <summary>The most characters one event may carry. A provider that sends more is treated as a broken stream.</summary>
    public const int MaxEventChars = 4_000_000;

    public static bool IsEventStream(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A 4xx answer that blames streaming, from a provider or a proxy in front of it that does not stream. The adapter then asks again
    /// without streaming, and stops asking that offering to stream.
    /// </summary>
    public static bool IsStreamingRefusal(int statusCode, string body) =>
        statusCode is >= 400 and < 500 and not (401 or 403 or 404 or 408 or 429)
        && body.Contains("stream", StringComparison.OrdinalIgnoreCase);

    public static async IAsyncEnumerable<ServerSentEvent> ReadAsync(Stream body, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(body, Encoding.UTF8);
        string? name = null;
        var data = new StringBuilder();
        var hasData = false;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (hasData)
                {
                    yield return new ServerSentEvent(name, data.ToString());
                }

                name = null;
                data.Clear();
                hasData = false;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            switch (field)
            {
                case "event":
                    name = value;
                    break;
                case "data":
                    if (hasData)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    hasData = true;
                    if (data.Length > MaxEventChars)
                    {
                        throw new IOException("A server-sent event was larger than allowed.");
                    }

                    break;
            }
        }

        if (hasData)
        {
            yield return new ServerSentEvent(name, data.ToString());
        }
    }
}
