using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;

namespace AgentOS.Api;

/// <summary>
/// Access administration HTTP endpoints (ADR-0046, AOS-REQ-ACCESS-ADMIN-API): register principals, grant and revoke
/// actions, bind application roles, and read back the recorded audit log. Every change requires <see cref="AccessActions.Grant"/>
/// and cannot grant or revoke authority wider than the caller holds (ADR-0005).
/// </summary>
public static class AccessAdminApi
{
    public static void Map(WebApplication app, ApiAccess access, AdmissionPipeline pipeline, JsonSerializerOptions json)
    {
        app.MapPost("/v1/access/principals", (HttpRequest request, CancellationToken ct) =>
            RegisterPrincipalAsync(request, access, pipeline, json, ct));
        app.MapPost("/v1/access/grants", (HttpRequest request, CancellationToken ct) =>
            GrantAsync(request, access, pipeline, json, ct));
        app.MapDelete("/v1/access/grants", (HttpRequest request, CancellationToken ct) =>
            RevokeGrantAsync(request, access, pipeline, json, ct));
        app.MapPost("/v1/access/grants/revoke", (HttpRequest request, CancellationToken ct) =>
            RevokeGrantAsync(request, access, pipeline, json, ct));
        app.MapPut("/v1/access/roles", (HttpRequest request, CancellationToken ct) =>
            BindRoleAsync(request, access, pipeline, json, ct));
        app.MapGet("/v1/access/changes", (HttpRequest request, CancellationToken ct) =>
            ListChangesAsync(request, access, pipeline, json, ct));
    }

    private static async Task<(Caller? Caller, AccessRegistry? Registry, IResult? Refusal)> AuthenticateAdminAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, string[] resources, JsonSerializerOptions json, CancellationToken ct)
    {
        var check = await access.CheckAsync(request.HttpContext, ct).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            if (check.Challenge is { } challenge)
            {
                request.HttpContext.Response.Headers.WWWAuthenticate = challenge;
            }

            return (null, null, Problem(json, check.Status, check.Message));
        }

        if (access.Registry is not { } registry)
        {
            return (null, null, Problem(json, StatusCodes.Status403Forbidden, "Access administration requires token authentication with a registry."));
        }

        if (!pipeline.Permits(caller.Tenant, caller.Principal.Id, AccessActions.Grant, resources))
        {
            return (null, null, Problem(json, StatusCodes.Status403Forbidden, $"The caller does not hold '{AccessActions.Grant}' for this change."));
        }

        return (caller, registry, null);
    }

    private static async Task<IResult> RegisterPrincipalAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, JsonSerializerOptions json, CancellationToken ct)
    {
        var (caller, registry, refusal) = await AuthenticateAdminAsync(request, access, pipeline, [ResourcePattern.Any], json, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var (body, parseError) = await ReadBodyAsync<RegisterPrincipalRequest>(request, json, ct).ConfigureAwait(false);
        if (parseError is not null)
        {
            return parseError;
        }

        if (string.IsNullOrWhiteSpace(body!.PrincipalId) || !Enum.TryParse<PrincipalKind>(body.Kind, ignoreCase: true, out var kind))
        {
            return Problem(json, StatusCodes.Status400BadRequest, "Both 'principalId' and 'kind' ('Human' or 'Service') are required.");
        }

        try
        {
            var change = await registry!.RegisterPrincipalAsync(
                caller!.Tenant, caller.Principal.Id, new PrincipalId(body.PrincipalId.Trim()), kind, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            return Results.Json(new
            {
                principal = new { tenant = caller.Tenant.Value, id = body.PrincipalId.Trim(), kind = kind.ToString() },
                change = ToChangeResponse(change),
            }, json);
        }
        catch (AccessRecordsException ex)
        {
            return Problem(json, StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    private static async Task<IResult> GrantAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, JsonSerializerOptions json, CancellationToken ct)
    {
        var (body, parseError) = await ReadBodyAsync<GrantAccessRequest>(request, json, ct).ConfigureAwait(false);
        if (parseError is not null)
        {
            // Still authenticate first so unauthenticated callers always get 401.
            var check = await access.CheckAsync(request.HttpContext, ct).ConfigureAwait(false);
            if (check.Caller is null)
            {
                if (check.Challenge is { } challenge)
                    request.HttpContext.Response.Headers.WWWAuthenticate = challenge;
                return Problem(json, check.Status, check.Message);
            }

            return parseError;
        }

        var resource = string.IsNullOrWhiteSpace(body!.Resource) ? ResourcePattern.Any : body.Resource.Trim();
        var (caller, registry, refusal) = await AuthenticateAdminAsync(request, access, pipeline, [resource], json, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (string.IsNullOrWhiteSpace(body.PrincipalId) || string.IsNullOrWhiteSpace(body.Action))
        {
            return Problem(json, StatusCodes.Status400BadRequest, "Both 'principalId' and 'action' are required.");
        }

        var action = body.Action.Trim();
        var targetPrincipal = new PrincipalId(body.PrincipalId.Trim());
        var now = DateTimeOffset.UtcNow;

        if (!pipeline.Permits(caller!.Tenant, caller.Principal.Id, action, [resource]))
        {
            return Problem(json, StatusCodes.Status403Forbidden, $"The caller does not hold '{action}' on '{resource}' and cannot grant it.");
        }

        try
        {
            var change = await registry!.GrantAsync(
                caller.Tenant, caller.Principal.Id, targetPrincipal, action, resource, body.Expires, now, ct).ConfigureAwait(false);
            return Results.Json(new
            {
                grant = new { tenant = caller.Tenant.Value, principalId = targetPrincipal.Value, action, resource, expires = body.Expires, grantor = caller.Principal.Id.Value },
                change = ToChangeResponse(change),
            }, json);
        }
        catch (AccessRecordsException ex)
        {
            var status = ex.Message.Contains("is given by", StringComparison.Ordinal)
                ? StatusCodes.Status403Forbidden
                : StatusCodes.Status400BadRequest;
            return Problem(json, status, ex.Message);
        }
    }

    private static async Task<IResult> RevokeGrantAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, JsonSerializerOptions json, CancellationToken ct)
    {
        var (body, parseError) = await ReadBodyAsync<RevokeGrantRequest>(request, json, ct).ConfigureAwait(false);
        if (parseError is not null)
        {
            var check = await access.CheckAsync(request.HttpContext, ct).ConfigureAwait(false);
            if (check.Caller is null)
            {
                if (check.Challenge is { } challenge)
                    request.HttpContext.Response.Headers.WWWAuthenticate = challenge;
                return Problem(json, check.Status, check.Message);
            }

            return parseError;
        }

        var resource = string.IsNullOrWhiteSpace(body!.Resource) ? ResourcePattern.Any : body.Resource.Trim();
        var (caller, registry, refusal) = await AuthenticateAdminAsync(request, access, pipeline, [resource], json, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (string.IsNullOrWhiteSpace(body.PrincipalId) || string.IsNullOrWhiteSpace(body.Action))
        {
            return Problem(json, StatusCodes.Status400BadRequest, "Both 'principalId' and 'action' are required.");
        }

        var action = body.Action.Trim();
        if (!pipeline.Permits(caller!.Tenant, caller.Principal.Id, action, [resource]))
        {
            return Problem(json, StatusCodes.Status403Forbidden, $"The caller does not hold '{action}' on '{resource}' and cannot revoke it.");
        }

        var change = await registry!.RevokeGrantAsync(
            caller.Tenant, caller.Principal.Id, new PrincipalId(body.PrincipalId.Trim()), action, resource, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        return Results.Json(new
        {
            revoked = true,
            change = ToChangeResponse(change),
        }, json);
    }

    private static async Task<IResult> BindRoleAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, JsonSerializerOptions json, CancellationToken ct)
    {
        var (body, parseError) = await ReadBodyAsync<BindRoleRequest>(request, json, ct).ConfigureAwait(false);
        if (parseError is not null)
        {
            var check = await access.CheckAsync(request.HttpContext, ct).ConfigureAwait(false);
            if (check.Caller is null)
            {
                if (check.Challenge is { } challenge)
                    request.HttpContext.Response.Headers.WWWAuthenticate = challenge;
                return Problem(json, check.Status, check.Message);
            }

            return parseError;
        }

        if (string.IsNullOrWhiteSpace(body!.Application) || string.IsNullOrWhiteSpace(body.Role))
        {
            return Problem(json, StatusCodes.Status400BadRequest, "Both 'application' and 'role' are required.");
        }

        string[] resources = [ResourcePattern.Application(body.Application.Trim()), ResourcePattern.Any];
        var (caller, registry, refusal) = await AuthenticateAdminAsync(request, access, pipeline, resources, json, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var principals = (body.Principals ?? []).Select(id => new PrincipalId(id.Trim())).ToList();
        var groups = (body.Groups ?? []).Select(group => group.Trim()).ToList();
        var binding = new RoleBinding(caller!.Tenant, body.Application.Trim(), body.Role.Trim(), principals, groups);
        try
        {
            var change = await registry!.BindRoleAsync(caller.Tenant, caller.Principal.Id, binding, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            return Results.Json(new
            {
                binding = new
                {
                    tenant = binding.Tenant.Value,
                    application = binding.Application,
                    role = binding.Role,
                    principals = binding.Principals.Select(id => id.Value).ToArray(),
                    groups = binding.Groups,
                },
                change = ToChangeResponse(change),
            }, json);
        }
        catch (AccessRecordsException ex)
        {
            return Problem(json, StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    private static async Task<IResult> ListChangesAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, JsonSerializerOptions json, CancellationToken ct)
    {
        var (caller, registry, refusal) = await AuthenticateAdminAsync(request, access, pipeline, [ResourcePattern.Any], json, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var changes = await registry!.ChangesAsync(caller!.Tenant, ct).ConfigureAwait(false);
        return Results.Json(new
        {
            tenant = caller.Tenant.Value,
            changes = changes.Select(ToChangeResponse).ToArray(),
        }, json);
    }

    private static async Task<(T? Body, IResult? Error)> ReadBodyAsync<T>(HttpRequest request, JsonSerializerOptions json, CancellationToken ct)
    {
        try
        {
            var body = await request.ReadFromJsonAsync<T>(json, ct).ConfigureAwait(false);
            return body is null
                ? (default, Problem(json, StatusCodes.Status400BadRequest, "Request body is required."))
                : (body, null);
        }
        catch (JsonException)
        {
            return (default, Problem(json, StatusCodes.Status400BadRequest, "Request body is not valid JSON."));
        }
    }

    private static AccessChangeResponse ToChangeResponse(AccessChangeRecord change) =>
        new(change.Sequence, change.Tenant.Value, change.Actor.Value, change.OccurredAt, change.Kind, change.Target, change.Summary);

    private static IResult Problem(JsonSerializerOptions json, int status, string message) =>
        Results.Json(new { message }, json, statusCode: status);
}

public sealed record RegisterPrincipalRequest(string? PrincipalId, string? Kind);

public sealed record GrantAccessRequest(string? PrincipalId, string? Action, string? Resource = null, DateTimeOffset? Expires = null);

public sealed record RevokeGrantRequest(string? PrincipalId, string? Action, string? Resource = null);

public sealed record BindRoleRequest(string? Application, string? Role, IReadOnlyList<string>? Principals = null, IReadOnlyList<string>? Groups = null);

public sealed record AccessChangeResponse(long Sequence, string Tenant, string Actor, DateTimeOffset OccurredAt, string Kind, string Target, string Summary);
