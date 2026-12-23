using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Api;

/// <summary>
/// Listing and deciding an execution's approval requests (ADR-0056, decisions 3 to 5, 13 and 14). A request is shown, with
/// its action, target and arguments, only to a caller who holds its role and whose access covers the execution; any other
/// caller learns nothing, not even that it exists. A decision is an admitted <see cref="CommandTypes.DecideApproval"/>.
/// </summary>
public static partial class ExecutionApi
{
    private const string NotDecidableMessage = "There is no approval with this id that the issuer may decide.";

    private static async Task<IResult> ListApprovalsAsync(
        string id, string? stateFilter, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store,
        Func<TenantId, string, string, PrincipalId, bool> holdsRole, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        var execution = await store.FindExecutionAsync(new ExecutionId(id), cancellation).ConfigureAwait(false);
        if (execution is null || execution.Tenant != caller.Tenant)
        {
            return Results.NotFound();
        }

        string[] resources = [ResourcePattern.Execution(id), ResourcePattern.Application(execution.ApplicationName)];
        if (!pipeline.Permits(caller.Tenant, caller.Principal.Id, AdmissionActions.ReadExecution, resources)
            && !pipeline.Permits(caller.Tenant, caller.Principal.Id, AdmissionActions.DecideApproval, resources))
        {
            return Problem(StatusCodes.Status403Forbidden, "The caller may not read this execution's approvals.");
        }

        var mode = string.IsNullOrWhiteSpace(stateFilter) ? "pending" : stateFilter.Trim().ToLowerInvariant();
        if (mode is not ("pending" or "decided" or "all"))
        {
            return Problem(StatusCodes.Status400BadRequest, "state must be 'pending', 'decided', or 'all'.");
        }

        var visible = (execution.Approvals ?? [])
            .Where(approval => mode switch
            {
                "pending" => approval.IsPending,
                "decided" => !approval.IsPending,
                _ => true,
            })
            .Where(approval => holdsRole(caller.Tenant, execution.ApplicationName, approval.Role, caller.Principal.Id))
            .Select(ToApprovalResponse)
            .ToArray();
        return Results.Json(new ApprovalListResponse(id, execution.Revision, visible), Json);
    }

    /// <summary>
    /// Decides a pending approval through kernel admission as <see cref="CommandTypes.DecideApproval"/> (ADR-0056, decisions 3 to 5).
    /// A caller without the request's role receives the exact same 404 response as for a request that does not exist.
    /// </summary>
    private static async Task<IResult> DecideApprovalAsync(
        string id, string approvalId, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store,
        ExecutionWorker? worker, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        DecideApprovalRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<DecideApprovalRequest>(Json, cancellation).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Problem(StatusCodes.Status400BadRequest, "Request body is not valid JSON.");
        }

        if (body?.Approved is not { } approved)
        {
            return Problem(StatusCodes.Status400BadRequest, "Say whether the request is approved: 'approved' must be true or false.");
        }

        var execution = await store.FindExecutionAsync(new ExecutionId(id), cancellation).ConfigureAwait(false);
        if (execution is null || execution.Tenant != caller.Tenant)
        {
            return Problem(StatusCodes.Status404NotFound, NotDecidableMessage);
        }

        var executionId = new ExecutionId(id);
        var commandId = string.IsNullOrWhiteSpace(body.CommandId) ? NewId("cmd") : body.CommandId;
        var idempotencyKey = string.IsNullOrWhiteSpace(body.IdempotencyKey) ? $"decide:{id}:{approvalId}:{commandId}" : body.IdempotencyKey;
        var correlationId = string.IsNullOrWhiteSpace(body.CorrelationId) ? id : body.CorrelationId;
        var command = new CommandEnvelope(
            new CommandId(commandId),
            idempotencyKey,
            CommandTypes.DecideApproval,
            AdmissionPipeline.SupportedTypeVersion,
            new SubjectRef(SubjectKinds.Execution, id),
            ExpectedRevision: execution.Revision,
            caller.Principal,
            caller.Tenant,
            executionId,
            new CorrelationId(correlationId),
            CausationId: null,
            new DecideApprovalPayload(approvalId, approved, string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason));

        var result = await pipeline.SubmitAsync(command, cancellation).ConfigureAwait(false);
        if (!result.Accepted && result.Rule == "approval-not-decidable")
        {
            // Same status and body whether the request does not exist or the caller lacks its role (ADR-0056, decision 14).
            return Problem(StatusCodes.Status404NotFound, NotDecidableMessage);
        }

        var visible = Visible(result.State, caller.Tenant.Value);
        if (result.Accepted && visible is { Phase: ExecutionPhase.Running } && worker is not null)
        {
            worker.TryResume(executionId);
        }

        var status = result.Accepted ? StatusCodes.Status200OK : StatusFor(result);
        return Results.Json(ToResponse(result, visible), Json, statusCode: status);
    }

    private static ApprovalResponse ToApprovalResponse(ApprovalRequest approval)
    {
        var command = approval.Command;
        var arguments = JsonSerializer.SerializeToElement(command.Payload, command.Payload.GetType(), Json);
        var workItem = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("workItemName", out var named) && named.ValueKind == JsonValueKind.String
            ? named.GetString()
            : null;
        var target = command.Target is { } subject ? subject.Kind + ":" + subject.Id : "";
        return new ApprovalResponse(
            approval.Id,
            workItem,
            command.Issuer?.Id.Value ?? "",
            command.Type,
            target,
            arguments,
            approval.Stage,
            approval.Rule,
            approval.Role,
            StatusName(approval.Status),
            approval.Deadline,
            approval.Decider,
            approval.Reason);
    }

    internal static string StatusName(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Pending => "pending",
        ApprovalStatus.Approved => "approved",
        ApprovalStatus.Refused => "refused",
        ApprovalStatus.Expired => "expired",
        _ => status.ToString().ToLowerInvariant(),
    };
}

/// <summary>The approval requests of an execution that the caller may decide (ADR-0056, decision 14).</summary>
public sealed record ApprovalListResponse(string ExecutionId, long Revision, IReadOnlyList<ApprovalResponse> Approvals);

/// <summary>
/// One parked command awaiting, or past, a person's decision (ADR-0056, decisions 1 and 14).
/// </summary>
/// <param name="WorkItemName">The step that issued the command, when its arguments name one.</param>
/// <param name="Requester">The principal that issued the parked command.</param>
/// <param name="CommandType">The action asked for: the parked command's type.</param>
/// <param name="Target">What the command acts on, as <c>kind:id</c>.</param>
/// <param name="Arguments">The command's arguments exactly as they are admitted again if approved.</param>
/// <param name="Status"><c>pending</c>, <c>approved</c>, <c>refused</c> or <c>expired</c>.</param>
public sealed record ApprovalResponse(
    string Id,
    string? WorkItemName,
    string Requester,
    string CommandType,
    string Target,
    JsonElement Arguments,
    string Stage,
    string Rule,
    string Role,
    string Status,
    DateTimeOffset? Deadline = null,
    string? Decider = null,
    string? Reason = null);

/// <summary>A decision on a pending approval. <see cref="Approved"/> is required: true approves, false refuses.</summary>
public sealed record DecideApprovalRequest(
    bool? Approved,
    string? Reason = null,
    string? IdempotencyKey = null,
    string? CommandId = null,
    string? CorrelationId = null);
