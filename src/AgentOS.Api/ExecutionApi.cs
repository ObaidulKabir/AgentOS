using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Api;

/// <summary>
/// Thin command HTTP surface. It builds a <see cref="CommandEnvelope"/> and submits it to the
/// kernel. It does not change execution state itself and it never calls a model (ADR-0004).
/// The event stream reads the execution log, which is the record of truth (Runtime §5).
/// </summary>
public static class ExecutionApi
{
    public const string TenantHeader = "X-AgentOS-Tenant";
    public const string PrincipalHeader = "X-AgentOS-Principal";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan StreamPollInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>One known caller for <c>dotnet run</c>. Tests pass their own catalog to the pipeline.</summary>
    public static AdmissionCatalog LocalCatalog() => new(
        [new PrincipalId("aos-api")],
        [new Grant(new TenantId("local"), new PrincipalId("aos-api"), AdmissionActions.StartExecution)]);

    public static WebApplication Create(IExecutionStore store, AdmissionPipeline pipeline, string[]? args = null, string? listenUrl = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pipeline);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args ?? [],
            ApplicationName = typeof(ExecutionApi).Assembly.GetName().Name,
        });
        builder.Logging.ClearProviders();
        if (listenUrl is not null)
        {
            builder.WebHost.UseUrls(listenUrl);
        }

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
        });

        var app = builder.Build();
        app.MapPost("/v1/executions", (HttpRequest request, CancellationToken cancellation) => Start(request, pipeline, cancellation));
        app.MapGet("/v1/executions/{id}", (string id, HttpRequest request) => ReadExecution(id, request, store));
        app.MapGet("/v1/executions/{id}/events", (string id, HttpRequest request) => ReadEvents(id, request, store));
        app.MapGet("/v1/executions/{id}/events/stream", (HttpContext context, string id, long? after, CancellationToken cancellation) =>
            StreamEvents(context, id, after, store, cancellation));
        return app;
    }

    private static async Task<IResult> Start(HttpRequest request, AdmissionPipeline pipeline, CancellationToken cancellation)
    {
        if (!TryCaller(request, out var tenant, out var principal, out var headerError))
        {
            return headerError;
        }

        StartExecutionRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<StartExecutionRequest>(Json, cancellation).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Problem(StatusCodes.Status400BadRequest, "Request body is not valid JSON.");
        }

        if (body is null)
        {
            return Problem(StatusCodes.Status400BadRequest, "Request body is required.");
        }

        var executionId = body.ExecutionId ?? "";
        var command = new CommandEnvelope(
            new CommandId(string.IsNullOrWhiteSpace(body.CommandId) ? NewId("cmd") : body.CommandId),
            body.IdempotencyKey ?? "",
            CommandTypes.StartExecution,
            AdmissionPipeline.SupportedTypeVersion,
            new SubjectRef(SubjectKinds.Execution, executionId),
            ExpectedRevision: null,
            new Principal(new PrincipalId(principal), CommandOrigin.Human),
            new TenantId(tenant),
            new ExecutionId(executionId),
            new CorrelationId(body.CorrelationId ?? ""),
            CausationId: null,
            new StartExecutionPayload(body.ApplicationName ?? ""));

        var result = pipeline.Submit(command);
        var visible = Visible(result.State, tenant);
        return Results.Json(ToResponse(result, visible), Json, statusCode: StatusFor(result));
    }

    private static IResult ReadExecution(string id, HttpRequest request, IExecutionStore store)
    {
        if (!TryCaller(request, out var tenant, out _, out var headerError))
        {
            return headerError;
        }

        var state = store.FindExecution(new ExecutionId(id));
        if (state is null || state.Tenant.Value != tenant)
        {
            return Results.NotFound();
        }

        return Results.Json(ToExecution(state), Json);
    }

    private static IResult ReadEvents(string id, HttpRequest request, IExecutionStore store)
    {
        if (!TryCaller(request, out var tenant, out _, out var headerError))
        {
            return headerError;
        }

        var executionId = new ExecutionId(id);
        var state = store.FindExecution(executionId);
        if (state is null || state.Tenant.Value != tenant)
        {
            return Results.NotFound();
        }

        var events = store.ExecutionEvents(executionId).Select(ToEvent).ToArray();
        return Results.Json(new EventListResponse(id, state.Revision, events), Json);
    }

    /// <summary>
    /// Server-sent events for one execution, in sequence order. <paramref name="after"/>, or the
    /// Last-Event-ID header when the query is omitted, is the last sequence the caller already has.
    /// Events at or below that sequence are not sent again. The connection then stays open and
    /// sends events that commit later.
    /// </summary>
    private static async Task StreamEvents(HttpContext context, string id, long? after, IExecutionStore store, CancellationToken cancellation)
    {
        var response = context.Response;
        if (!TryCaller(context.Request, out var tenant, out _, out _))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(new { message = "Tenant and principal headers are required." }, Json, cancellation);
            return;
        }

        if (!TryResumePosition(context.Request, after, out var position, out var positionError))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(new { message = positionError }, Json, cancellation);
            return;
        }

        var executionId = new ExecutionId(id);
        var state = store.FindExecution(executionId);
        if (state is null || state.Tenant.Value != tenant)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                state = store.FindExecution(executionId);
                if (state is null || state.Tenant.Value != tenant)
                {
                    break;
                }

                foreach (var item in store.ExecutionEvents(executionId))
                {
                    if (item.Sequence <= position)
                    {
                        continue;
                    }

                    await WriteEvent(response, item, cancellation);
                    position = item.Sequence;
                }

                await Task.Delay(StreamPollInterval, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private static bool TryResumePosition(HttpRequest request, long? after, out long position, out string error)
    {
        if (after is < 0)
        {
            position = 0;
            error = "The after sequence cannot be negative.";
            return false;
        }

        if (after is not null)
        {
            position = after.Value;
            error = "";
            return true;
        }

        if (!request.Headers.TryGetValue("Last-Event-ID", out var last))
        {
            position = 0;
            error = "";
            return true;
        }

        if (last.Count == 1 && long.TryParse(last[0], out position) && position >= 0)
        {
            error = "";
            return true;
        }

        position = 0;
        error = "Last-Event-ID must be a sequence number.";
        return false;
    }

    private static async Task WriteEvent(HttpResponse response, EventEnvelope item, CancellationToken cancellation)
    {
        var payload = JsonSerializer.Serialize(ToEvent(item), Json);
        await response.WriteAsync($"id: {item.Sequence}\n", cancellation);
        await response.WriteAsync($"event: {item.Type}\n", cancellation);
        foreach (var line in payload.Split('\n'))
        {
            await response.WriteAsync($"data: {line}\n", cancellation);
        }

        await response.WriteAsync("\n", cancellation);
        await response.Body.FlushAsync(cancellation);
    }

    private static EventResponse ToEvent(EventEnvelope item) => new(
        item.Id.Value,
        item.Type,
        item.Sequence,
        item.OccurredAt,
        item.Actor.Id.Value,
        item.Actor.Origin.ToString(),
        item.CorrelationId.Value,
        item.CausationId,
        JsonSerializer.Deserialize<JsonElement>(item.PayloadJson, Json));

    private static bool TryCaller(HttpRequest request, out string tenant, out string principal, out IResult error)
    {
        tenant = SingleHeader(request, TenantHeader);
        principal = SingleHeader(request, PrincipalHeader);
        if (tenant.Length == 0 || principal.Length == 0)
        {
            error = Problem(StatusCodes.Status400BadRequest, "Tenant and principal headers are required.");
            return false;
        }

        error = Results.Empty;
        return true;
    }

    private static string SingleHeader(HttpRequest request, string name)
    {
        if (!request.Headers.TryGetValue(name, out var values) || values.Count != 1)
        {
            return "";
        }

        return values[0]?.Trim() ?? "";
    }

    private static ExecutionState? Visible(ExecutionState? state, string tenant) =>
        state is not null && state.Tenant.Value == tenant ? state : null;

    private static int StatusFor(AdmissionResult result)
    {
        if (result.Accepted)
        {
            return result.Duplicate ? StatusCodes.Status200OK : StatusCodes.Status201Created;
        }

        return result.RejectionCode switch
        {
            "unauthenticated" => StatusCodes.Status401Unauthorized,
            "forbidden" => StatusCodes.Status403Forbidden,
            "conflict" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };
    }

    private static AdmissionResponse ToResponse(AdmissionResult result, ExecutionState? state) => new(
        result.Accepted,
        result.Duplicate,
        result.DecidingStage.ToString(),
        result.Rule,
        result.RejectionCode,
        result.Message,
        state is null ? null : ToExecution(state),
        result.Trace.Select(stage => new StageResponse(stage.Stage.ToString(), stage.Rule, stage.Outcome.ToString())).ToArray());

    private static ExecutionResponse ToExecution(ExecutionState state) => new(
        state.Id.Value,
        state.Tenant.Value,
        state.ApplicationName,
        state.Phase.ToString(),
        state.Revision);

    private static IResult Problem(int status, string message) =>
        Results.Json(new { message }, Json, statusCode: status);

    private static string NewId(string prefix) => prefix + "-" + Guid.NewGuid().ToString("n");
}

public sealed record StartExecutionRequest(
    string? IdempotencyKey,
    string? ExecutionId,
    string? ApplicationName,
    string? CorrelationId,
    string? CommandId);

public sealed record AdmissionResponse(
    bool Accepted,
    bool Duplicate,
    string DecidingStage,
    string Rule,
    string? RejectionCode,
    string Message,
    ExecutionResponse? Execution,
    IReadOnlyList<StageResponse> Trace);

public sealed record ExecutionResponse(string Id, string Tenant, string ApplicationName, string Phase, long Revision);

public sealed record StageResponse(string Stage, string Rule, string Outcome);

public sealed record EventListResponse(string ExecutionId, long Revision, IReadOnlyList<EventResponse> Events);

public sealed record EventResponse(
    string Id,
    string Type,
    long Sequence,
    DateTimeOffset OccurredAt,
    string Actor,
    string Origin,
    string CorrelationId,
    string CausationId,
    JsonElement Payload);
