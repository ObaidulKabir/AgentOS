using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOS.Gateways.Tools;

/// <summary>The effect classes an AOL capability may declare (AOL §4.3; ADR-0039).</summary>
public static class EffectClasses
{
    public static readonly IReadOnlyList<string> All =
        ["none", "read.internal", "read.external", "write.internal", "write.external"];
}

/// <summary>
/// One HTTP tool, configured in the environment (ADR-0039 rule 4). The address is the only host the gateway will
/// call (rule 5). <see cref="PathTemplate"/> may name arguments as <c>{name}</c>; the rest go in the query string for
/// GET and in a JSON body otherwise. <see cref="IdempotencyHeader"/> names the header that carries the idempotency key,
/// when the tool accepts one.
/// </summary>
public sealed record HttpToolBinding
{
    public HttpToolBinding(string capability, string effectClass, string method, Uri baseUrl, string pathTemplate, string? idempotencyHeader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(pathTemplate);
        if (!EffectClasses.All.Contains(effectClass))
        {
            throw new ArgumentException($"'{effectClass}' is not an effect class: one of {string.Join(", ", EffectClasses.All)}.", nameof(effectClass));
        }

        if (!baseUrl.IsAbsoluteUri || (baseUrl.Scheme != Uri.UriSchemeHttps && !(baseUrl.Scheme == Uri.UriSchemeHttp && baseUrl.IsLoopback)))
        {
            throw new ArgumentException("A tool's address must use https, or http on this machine only.", nameof(baseUrl));
        }

        if (!pathTemplate.StartsWith('/') || pathTemplate.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException("A tool's path must start with '/' and stay on the tool's own address.", nameof(pathTemplate));
        }

        Capability = capability;
        EffectClass = effectClass;
        Method = method.ToUpperInvariant();
        BaseUrl = baseUrl;
        PathTemplate = pathTemplate;
        IdempotencyHeader = idempotencyHeader;
    }

    public string Capability { get; }

    public string EffectClass { get; }

    public string Method { get; }

    public Uri BaseUrl { get; }

    public string PathTemplate { get; }

    public string? IdempotencyHeader { get; }
}

/// <summary>A call the gateway refused before anything left the machine. Nothing was sent, so nothing can have happened.</summary>
public sealed class ToolRefusedException(string message) : Exception(message);

/// <summary>
/// A call that was sent but produced no answer (timeout, connection cut). The tool may or may not have acted, so for a
/// write the step must not retry blindly (ADR-0014 rule 5).
/// </summary>
public sealed class ToolOutcomeUnknownException(string message, Exception inner) : Exception(message, inner);

/// <summary>What the tool answered. A 4xx or 5xx answer is a recorded outcome, not an exception: the tool did reply.</summary>
public sealed record ToolCallOutcome(int Status, string Body)
{
    public bool Succeeded => Status is >= 200 and < 300;
}

/// <summary>
/// Calls HTTP tools for capabilities (ADR-0039 step one). It holds credentials and checks the address and arguments
/// before sending; it does not decide whether a call is allowed (that is the kernel's admission, ADR-0015).
/// </summary>
public sealed class HttpToolGateway(IReadOnlyDictionary<string, HttpToolBinding> bindings, HttpClient http, IReadOnlyDictionary<string, string>? apiKeys = null) : IToolGateway
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, HttpToolBinding> _bindings = new(bindings, StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keys = new(apiKeys ?? new Dictionary<string, string>(), StringComparer.Ordinal);

    public async Task<ToolCallOutcome> InvokeAsync(
        string capability, string idempotencyKey, IReadOnlyDictionary<string, JsonNode?> arguments, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!_bindings.TryGetValue(capability, out var binding))
        {
            throw new ToolRefusedException($"no tool is bound to capability '{capability}'");
        }

        var (path, remaining) = Expand(binding, arguments);
        // Joined as text, so a base address with its own path (https://host/v1) keeps that path.
        var uri = new Uri(binding.BaseUrl.AbsoluteUri.TrimEnd('/') + path + (binding.Method == "GET" ? Query(remaining) : ""));
        if (uri.Host != binding.BaseUrl.Host || uri.Port != binding.BaseUrl.Port || uri.Scheme != binding.BaseUrl.Scheme)
        {
            throw new ToolRefusedException($"'{capability}' would leave its address {binding.BaseUrl.Host}");
        }

        using var request = new HttpRequestMessage(new HttpMethod(binding.Method), uri);
        if (binding.Method != "GET")
        {
            request.Content = JsonContent.Create(remaining, options: Json);
        }

        if (binding.IdempotencyHeader is not null)
        {
            request.Headers.TryAddWithoutValidation(binding.IdempotencyHeader, idempotencyKey);
        }

        if (_keys.TryGetValue(capability, out var key))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new ToolCallOutcome((int)response.StatusCode, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
        {
            throw new ToolOutcomeUnknownException($"'{capability}' sent but gave no answer: {ex.Message}", ex);
        }
    }

    private static (string Path, JsonObject Remaining) Expand(HttpToolBinding binding, IReadOnlyDictionary<string, JsonNode?> arguments)
    {
        var remaining = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            remaining[name] = value?.DeepClone();
        }

        var path = new StringBuilder();
        var template = binding.PathTemplate;
        var index = 0;
        while (index < template.Length)
        {
            var open = template.IndexOf('{', index);
            if (open < 0)
            {
                path.Append(template, index, template.Length - index);
                break;
            }

            var close = template.IndexOf('}', open);
            if (close < 0)
            {
                throw new ToolRefusedException($"the path of '{binding.Capability}' has an unclosed placeholder");
            }

            path.Append(template, index, open - index);
            var name = template[(open + 1)..close];
            if (!remaining.TryGetPropertyValue(name, out var value) || value is null)
            {
                throw new ToolRefusedException($"'{binding.Capability}' needs the argument '{name}' for its path");
            }

            path.Append(Uri.EscapeDataString(value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value.ToJsonString()));
            remaining.Remove(name);
            index = close + 1;
        }

        return (path.ToString(), remaining);
    }

    private static string Query(JsonObject arguments)
    {
        if (arguments.Count == 0)
        {
            return "";
        }

        return "?" + string.Join("&", arguments.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value is JsonValue v && v.TryGetValue<string>(out var text) ? text : pair.Value?.ToJsonString() ?? "")));
    }
}
