using System.Net;
using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using Microsoft.AspNetCore.Http;

namespace AgentOS.Api;

/// <summary>A caller the host has identified: the tenant it acts in and the principal it acts as.</summary>
public sealed record Caller(TenantId Tenant, Principal Principal);

/// <summary>The outcome of identifying a request's caller: a caller, or the answer to send instead.</summary>
public sealed record CallerCheck(Caller? Caller, int Status = StatusCodes.Status200OK, string Message = "", string? Challenge = null)
{
    public static CallerCheck Allowed(Caller caller) => new(caller);

    public static CallerCheck Refused(int status, string message, string? challenge = null) => new(null, status, message, challenge);
}

/// <summary>
/// How the API identifies its callers (ADR-0046). With tokens, a bearer token from a trusted issuer proves who the caller is,
/// and the access registry says whether that caller is registered and what kind of principal it is; what it may do is decided
/// by grants, at admission or before a read. In the local header mode, which exists for development on this machine only, the
/// tenant and principal headers name the caller.
/// </summary>
public sealed class ApiAccess
{
    private const string Bearer = "Bearer";
    private const string Unregistered = "The caller is not registered here.";

    private readonly TokenAuthenticator? _tokens;
    private readonly AccessRegistry? _registry;

    private ApiAccess(TokenAuthenticator? tokens, AccessRegistry? registry)
    {
        _tokens = tokens;
        _registry = registry;
    }

    /// <summary>Callers authenticate with bearer tokens from <paramref name="tokens"/>' issuers and must be registered in <paramref name="registry"/>.</summary>
    public static ApiAccess Tokens(TokenAuthenticator tokens, AccessRegistry registry) =>
        new(tokens ?? throw new ArgumentNullException(nameof(tokens)), registry ?? throw new ArgumentNullException(nameof(registry)));

    /// <summary>The tenant and principal headers name the caller, on requests between two addresses of this machine only.</summary>
    public static ApiAccess LocalHeaders() => new(null, null);

    public bool IsLocalHeaders => _tokens is null;

    internal AccessRegistry? Registry => _registry;

    public async Task<CallerCheck> CheckAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _tokens is null ? CheckHeaders(context) : await CheckTokenAsync(context, _tokens, _registry!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether a request came from this machine to this machine.</summary>
    public static bool IsLocal(ConnectionInfo connection) =>
        connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
        && (connection.LocalIpAddress is null || IPAddress.IsLoopback(connection.LocalIpAddress));

    private static CallerCheck CheckHeaders(HttpContext context)
    {
        if (!IsLocal(context.Connection))
        {
            // Off this machine the headers are not evidence of anything.
            return CallerCheck.Refused(StatusCodes.Status401Unauthorized, "A bearer token is required.", Bearer);
        }

        var tenant = SingleHeader(context.Request, ExecutionApi.TenantHeader);
        var principal = SingleHeader(context.Request, ExecutionApi.PrincipalHeader);
        return tenant.Length == 0 || principal.Length == 0
            ? CallerCheck.Refused(StatusCodes.Status400BadRequest, "Tenant and principal headers are required.")
            : CallerCheck.Allowed(new Caller(new TenantId(tenant), new Principal(new PrincipalId(principal), CommandOrigin.Human)));
    }

    private static async Task<CallerCheck> CheckTokenAsync(HttpContext context, TokenAuthenticator tokens, AccessRegistry registry, CancellationToken cancellationToken)
    {
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not { } header
            || !header.StartsWith(Bearer + " ", StringComparison.OrdinalIgnoreCase) || header.Length <= Bearer.Length + 1)
        {
            return CallerCheck.Refused(StatusCodes.Status401Unauthorized, "A bearer token is required.", Bearer);
        }

        if (!context.Request.IsHttps && !IsLocal(context.Connection))
        {
            return CallerCheck.Refused(StatusCodes.Status400BadRequest, "Tokens are accepted only over HTTPS.");
        }

        var identity = await tokens.AuthenticateAsync(header[(Bearer.Length + 1)..].Trim(), cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return CallerCheck.Refused(StatusCodes.Status401Unauthorized, "The bearer token is not valid.", Bearer + " error=\"invalid_token\"");
        }

        // One answer for an unregistered tenant and an unregistered principal, so neither can be probed for.
        if (registry.Tenant(identity.Tenant) is not { } tenant || !tenant.Issuers.Contains(identity.Issuer.Alias, StringComparer.Ordinal)
            || registry.Principal(identity.Tenant, identity.Principal) is not { } principal)
        {
            return CallerCheck.Refused(StatusCodes.Status403Forbidden, Unregistered);
        }

        var origin = principal.Kind == PrincipalKind.Service ? CommandOrigin.Application : CommandOrigin.Human;
        return CallerCheck.Allowed(new Caller(identity.Tenant, new Principal(principal.Id, origin)));
    }

    private static string SingleHeader(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0]?.Trim() ?? "" : "";
}
