using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentOS.Gateways.Sandbox;

namespace AgentOS.Agent.Sandbox;

/// <summary>How a deployment is used, which decides the isolation it must have (ADR-0058, decision 12).</summary>
public enum SandboxMode
{
    /// <summary>One person, their own machine and their own code. A hardened normal container is allowed, with a warning.</summary>
    Personal,

    /// <summary>A server, or more than one tenant. Commands run under gVisor on a container tool without root, or they do not run.</summary>
    Server,
}

/// <summary>
/// What the deployment allows a sandbox to do, read from the file <c>aos run --sandbox</c> names. An application cannot widen it: it
/// names its image and its folder, and the deployment decides whether they may be used.
/// </summary>
public sealed partial record SandboxSettings
{
    public SandboxMode Mode { get; init; } = SandboxMode.Personal;

    /// <summary>The images commands may run in, each pinned by its digest. The runtime pulls them; a command never does (decision 16).</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>Folders a workspace may be copied from, besides the application's own folder and the ones below it.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>Paths in a workspace that are copied although their name is on the deny list for secrets.</summary>
    public IReadOnlyList<string> Keep { get; init; } = [];

    /// <exception cref="SandboxException">The file cannot be read as settings.</exception>
    public static SandboxSettings Parse(string json)
    {
        SandboxSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<SandboxSettings>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new SandboxException("the sandbox settings are not valid: " + ex.Message, ex);
        }

        if (settings is not { Images: not null, Folders: not null, Keep: not null } || !Enum.IsDefined(settings.Mode))
        {
            throw new SandboxException("the sandbox settings are not valid: 'images', 'folders' and 'keep' are lists, and 'mode' is 'personal' or 'server'.");
        }

        foreach (var image in settings.Images)
        {
            if (!IsPinned(image))
            {
                throw new SandboxException($"the sandbox settings name the image '{image}', which is not pinned by its digest ('name@sha256:' and 64 characters).");
            }
        }

        if (settings.Folders.Concat(settings.Keep).Any(string.IsNullOrWhiteSpace))
        {
            throw new SandboxException("the sandbox settings hold an empty entry under 'folders' or 'keep'.");
        }

        return settings;
    }

    internal static bool IsPinned(string? image) => image is not null && PinnedImage().IsMatch(image);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._/:-]*@sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PinnedImage();

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };
}
