using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Runtime.Services;

namespace AgentOS.Api;

/// <summary>
/// Thin command HTTP surface. It builds a <see cref="CommandEnvelope"/> and submits it to the
/// kernel. It does not change execution state itself and its endpoints never call a model
/// (ADR-0004); with a hosted application, <see cref="ExecutionWorker"/> runs started executions.
/// The event stream reads the execution log, which is the record of truth (Runtime §5).
/// </summary>
public static partial class ExecutionApi
{
    public const string TenantHeader = "X-AgentOS-Tenant";
    public const string PrincipalHeader = "X-AgentOS-Principal";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan StreamPollInterval = TimeSpan.FromMilliseconds(20);

    public static readonly TenantId LocalTenant = new("local");

    public static readonly PrincipalId LocalCaller = new("aos-api");

    /// <summary>One known caller for <c>dotnet run</c> without a hosted application. Tests pass their own catalog to the pipeline.</summary>
    public static AdmissionCatalog LocalCatalog() => new(
        [LocalCaller],
        [new Grant(LocalTenant, LocalCaller, AdmissionActions.StartExecution), new Grant(LocalTenant, LocalCaller, AdmissionActions.ReadExecution)]);

    /// <param name="application">
    /// The application this host runs. With one, a started execution of that application runs in
    /// the background under its governance, and starts of any other application are refused.
    /// Without one, the API only records starts.
    /// </param>
    /// <param name="access">How callers are identified (ADR-0046): bearer tokens, or the local header mode.</param>
    /// <param name="trustedProxies">Proxies whose forwarded scheme and address are believed; no others.</param>
    /// <param name="readinessCheck">
    /// Whether the host can serve requests now, for <c>GET /health/ready</c>; for example whether its database answers.
    /// Without one the host is ready whenever its execution store answers.
    /// </param>
    /// <exception cref="InvalidOperationException">The local header mode was asked for on an address other than this machine's.</exception>
    public static WebApplication Create(
        IExecutionStore store, AdmissionPipeline pipeline, ApiAccess access, string[]? args = null, string? listenUrl = null,
        HostedApplication? application = null, IReadOnlyCollection<IPAddress>? trustedProxies = null,
        Func<CancellationToken, Task<bool>>? readinessCheck = null, ExternalDelegationFollower? externalDelegations = null,
        IModelOutputRelay? outputRelay = null, Func<TenantId, string, string, PrincipalId, bool>? holdsRole = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(access);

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

        var relay = outputRelay ?? (application is not null ? new InHostModelOutputRelay() : null);
        if (application is not null)
        {
            builder.Services.AddSingleton(application);
            builder.Services.AddSingleton(pipeline);
            if (relay is not null)
            {
                builder.Services.AddSingleton(relay);
            }

            builder.Services.AddSingleton(services => new ExecutionWorker(
                services.GetRequiredService<HostedApplication>(),
                services.GetRequiredService<AdmissionPipeline>(),
                services.GetRequiredService<ILogger<ExecutionWorker>>(),
                relay,
                store as IQuestionResumeStore));
            builder.Services.AddHostedService(services => services.GetRequiredService<ExecutionWorker>());
            if (store is ITimerStore timers)
            {
                var deployment = application.Deployment;
                builder.Services.AddSingleton(new TimerService(pipeline, timers, deployment.Tenant, deployment.ApplicationName, deployment.Host, application.Package));
                builder.Services.AddHostedService<TimerWorker>();
            }

            if (store is IQuestionResumeStore questions)
            {
                builder.Services.AddSingleton(questions);
                builder.Services.AddHostedService<QuestionResumeWorker>();
            }

            if (externalDelegations is not null)
            {
                builder.Services.AddSingleton(externalDelegations);
                builder.Services.AddHostedService<ExternalDelegationWorker>();
            }
        }

        if (access.IsLocalHeaders)
        {
            // The headers prove nothing, so this mode never listens beyond this machine (ADR-0046 decision 11).
            var urls = listenUrl ?? builder.Configuration[WebHostDefaults.ServerUrlsKey];
            var everywhere = urls is null && (builder.Configuration["HTTP_PORTS"] is not null || builder.Configuration["HTTPS_PORTS"] is not null);
            if (everywhere || (urls ?? "http://localhost:5000").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback))
            {
                throw new InvalidOperationException("the local header mode listens on this machine only; set the listen address to localhost or 127.0.0.1");
            }
        }

        var app = builder.Build();
        if (trustedProxies is { Count: > 0 })
        {
            var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            foreach (var proxy in trustedProxies)
            {
                forwarded.KnownProxies.Add(proxy);
            }

            app.UseForwardedHeaders(forwarded);
        }

        var worker = app.Services.GetService<ExecutionWorker>();

        // Health (ADR-0054): answered without a caller, and they name nothing about executions, tenants or settings.
        app.MapGet("/health/live", () => Results.Json(new HealthResponse("ok"), Json, statusCode: StatusCodes.Status200OK));
        app.MapGet("/health/ready", (CancellationToken cancellation) => CheckReadinessAsync(store, readinessCheck, cancellation));
        app.MapPost("/v1/executions", (HttpRequest request, CancellationToken cancellation) => StartAsync(request, access, pipeline, application, worker, cancellation));
        app.MapGet("/v1/executions/{id}", (string id, HttpRequest request, CancellationToken cancellation) =>
            ReadExecutionAsync(id, request, access, pipeline, store, cancellation));
        app.MapGet("/v1/executions/{id}/events", (string id, HttpRequest request, CancellationToken cancellation) =>
            ReadEventsAsync(id, request, access, pipeline, store, cancellation));
        app.MapGet("/v1/executions/{id}/events/stream", (HttpContext context, string id, long? after, bool? output, CancellationToken cancellation) =>
            StreamEventsAsync(context, id, after, output == true, access, pipeline, store, relay, cancellation));
        app.MapGet("/v1/executions/{id}/explanation", (string id, string? workItem, HttpRequest request, CancellationToken cancellation) =>
            ExplainStepAsync(id, workItem, request, access, pipeline, store, cancellation));
        var roleCheck = holdsRole ?? (access.Registry is { } registry ? registry.HoldsRole : (_, _, _, _) => false);
        app.MapGet("/v1/executions/{id}/outcome", (string id, HttpRequest request, CancellationToken cancellation) =>
            ReadOutcomeAsync(id, request, access, pipeline, store, cancellation));
        app.MapGet("/v1/executions/{id}/questions", (string id, string? state, HttpRequest request, CancellationToken cancellation) =>
            ListQuestionsAsync(id, state, request, access, pipeline, store, roleCheck, cancellation));
        app.MapPost("/v1/executions/{id}/questions/{questionId}/answer", (string id, string questionId, HttpRequest request, CancellationToken cancellation) =>
            AnswerQuestionAsync(id, questionId, request, access, pipeline, store, worker, cancellation));
        app.MapGet("/v1/executions/{id}/approvals", (string id, string? state, HttpRequest request, CancellationToken cancellation) =>
            ListApprovalsAsync(id, state, request, access, pipeline, store, roleCheck, cancellation));
        app.MapPost("/v1/executions/{id}/approvals/{approvalId}/decision", (string id, string approvalId, HttpRequest request, CancellationToken cancellation) =>
            DecideApprovalAsync(id, approvalId, request, access, pipeline, store, worker, cancellation));
        AccessAdminApi.Map(app, access, pipeline, Json);
        return app;
    }

    /// <summary>
    /// The execution a caller asked for, when it may read it. Another tenant's execution is not found, so its existence is not
    /// revealed; one in the caller's tenant without a grant of <see cref="AdmissionActions.ReadExecution"/> is forbidden.
    /// </summary>
    private static async Task<(ExecutionState? State, IResult? Refusal)> ReadableAsync(
        string id, Caller caller, AdmissionPipeline pipeline, IExecutionStore store, CancellationToken cancellation)
    {
        var state = await store.FindExecutionAsync(new ExecutionId(id), cancellation).ConfigureAwait(false);
        if (state is null || state.Tenant != caller.Tenant)
        {
            return (null, Results.NotFound());
        }

        string[] resources = [ResourcePattern.Execution(id), ResourcePattern.Application(state.ApplicationName)];
        return pipeline.Permits(caller.Tenant, caller.Principal.Id, AdmissionActions.ReadExecution, resources)
            ? (state, null)
            : (null, Problem(StatusCodes.Status403Forbidden, "The caller may not read this execution."));
    }

    private static IResult Refuse(HttpContext context, CallerCheck check)
    {
        if (check.Challenge is { } challenge)
        {
            context.Response.Headers.WWWAuthenticate = challenge;
        }

        return Problem(check.Status, check.Message);
    }

    private static async Task<IResult> StartAsync(
        HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, HostedApplication? application, ExecutionWorker? worker, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        var tenant = caller.Tenant.Value;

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

        // A hosted application is deployed in one tenant; to every other tenant it is not here.
        if (application is not null && (body.ApplicationName != application.Deployment.ApplicationName || caller.Tenant != application.Deployment.Tenant))
        {
            return Problem(StatusCodes.Status404NotFound, $"No application named '{body.ApplicationName}' is deployed here.");
        }

        var executionId = body.ExecutionId ?? "";
        var command = new CommandEnvelope(
            new CommandId(string.IsNullOrWhiteSpace(body.CommandId) ? NewId("cmd") : body.CommandId),
            body.IdempotencyKey ?? "",
            CommandTypes.StartExecution,
            AdmissionPipeline.SupportedTypeVersion,
            new SubjectRef(SubjectKinds.Execution, executionId),
            ExpectedRevision: null,
            caller.Principal,
            caller.Tenant,
            new ExecutionId(executionId),
            new CorrelationId(body.CorrelationId ?? ""),
            CausationId: null,
            new StartExecutionPayload(body.ApplicationName ?? "", body.Input ?? "", application?.Package, application?.Deployment.Outcome?.Declaration));

        var result = await pipeline.SubmitAsync(command, cancellation).ConfigureAwait(false);
        var visible = Visible(result.State, tenant);
        if (result.Accepted && visible is { Phase: ExecutionPhase.Running } && application is not null && !Equals(visible.Package, application.Package))
        {
            // An execution runs from the package it started with (ADR-0045). A host running another package, or
            // compiled source, does not resume it: its steps would be decided by a different build.
            return Problem(
                StatusCodes.Status409Conflict,
                $"Execution '{visible.Id.Value}' was started from {Describe(visible.Package)}; this host runs {Describe(application.Package)}, so it is not resumed here.");
        }

        if (result.Accepted && visible is { Phase: ExecutionPhase.Running } && worker is not null)
        {
            // A repeated start of a running execution resumes it, unless a run is already on it.
            worker.TryRun(new ExecutionRun(
                command.ExecutionId,
                command.CorrelationId,
                body.Input ?? "",
                new ExecutionStart(command.Issuer, command.IdempotencyKey, command.Id.Value)));
        }

        return Results.Json(ToResponse(result, visible), Json, statusCode: StatusFor(result));
    }

    private static async Task<IResult> ReadExecutionAsync(
        string id, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        var (state, refusal) = await ReadableAsync(id, caller, pipeline, store, cancellation).ConfigureAwait(false);
        return refusal ?? Results.Json(ToExecution(state!), Json);
    }

    /// <summary>
    /// How the execution's outcome stands and what that rests on (ADR-0063, points 4, 8 and 9). It shows a judge's rationale, which the
    /// explanation of a step withholds, and needs the same grant as the events that hold it. An execution without an outcome has a
    /// report too, so every ended execution answers the same question.
    /// </summary>
    private static async Task<IResult> ReadOutcomeAsync(
        string id, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        var (state, refusal) = await ReadableAsync(id, caller, pipeline, store, cancellation).ConfigureAwait(false);
        return refusal ?? Results.Json(OutcomeReport.Of(state!), Json);
    }

    private static async Task<IResult> ReadEventsAsync(
        string id, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        var (state, refusal) = await ReadableAsync(id, caller, pipeline, store, cancellation).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var executionId = new ExecutionId(id);
        var events = (await store.ExecutionEventsAsync(executionId, cancellationToken: cancellation).ConfigureAwait(false)).Select(ToEvent).ToArray();
        return Results.Json(new EventListResponse(id, state!.Revision, events), Json);
    }

    /// <summary>
    /// Lists an execution's questions visible to the caller (ADR-0056, decisions 13 and 14): only questions whose role the caller
    /// holds and whose execution the caller's access covers are returned. Any other question is omitted so callers without the
    /// role learn nothing, not even that it exists.
    /// </summary>
    private static async Task<IResult> ListQuestionsAsync(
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
            && !pipeline.Permits(caller.Tenant, caller.Principal.Id, AdmissionActions.Answer, resources))
        {
            return Problem(StatusCodes.Status403Forbidden, "The caller may not read this execution's questions.");
        }

        var mode = string.IsNullOrWhiteSpace(stateFilter) ? "open" : stateFilter.Trim().ToLowerInvariant();
        if (mode is not ("open" or "pending" or "answered" or "all"))
        {
            return Problem(StatusCodes.Status400BadRequest, "state must be 'open', 'pending', 'answered', or 'all'.");
        }

        var visible = (execution.Questions ?? [])
            .Where(question => mode switch
            {
                "open" or "pending" => !question.IsAnswered,
                "answered" => question.IsAnswered,
                _ => true,
            })
            .Where(question => holdsRole(caller.Tenant, execution.ApplicationName, question.Role, caller.Principal.Id))
            .Select(question => new QuestionResponse(
                question.Id, question.WorkItemName, question.Asker, question.Text, question.Choices, question.Role,
                question.IsAnswered, question.Answer, question.Answerer))
            .ToArray();
        return Results.Json(new QuestionListResponse(id, execution.Revision, visible), Json);
    }

    /// <summary>
    /// Answers an open question through kernel admission as <see cref="CommandTypes.AnswerQuestion"/> (ADR-0056, decisions 10, 13, 14).
    /// A caller without the question's role receives the exact same 404 response as for a question that does not exist (AC-5).
    /// </summary>
    private static async Task<IResult> AnswerQuestionAsync(
        string id, string questionId, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store,
        ExecutionWorker? worker, CancellationToken cancellation)
    {
        const string NotAnswerableMessage = "There is no question with this id that the issuer may answer.";

        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        AnswerQuestionRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<AnswerQuestionRequest>(Json, cancellation).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Problem(StatusCodes.Status400BadRequest, "Request body is not valid JSON.");
        }

        if (body is null)
        {
            return Problem(StatusCodes.Status400BadRequest, "Request body is required.");
        }

        var execution = await store.FindExecutionAsync(new ExecutionId(id), cancellation).ConfigureAwait(false);
        if (execution is null || execution.Tenant != caller.Tenant)
        {
            return Problem(StatusCodes.Status404NotFound, NotAnswerableMessage);
        }

        var executionId = new ExecutionId(id);
        var commandId = string.IsNullOrWhiteSpace(body.CommandId) ? NewId("cmd") : body.CommandId;
        var idempotencyKey = string.IsNullOrWhiteSpace(body.IdempotencyKey) ? $"answer:{id}:{questionId}:{commandId}" : body.IdempotencyKey;
        var correlationId = string.IsNullOrWhiteSpace(body.CorrelationId) ? id : body.CorrelationId;
        var command = new CommandEnvelope(
            new CommandId(commandId),
            idempotencyKey,
            CommandTypes.AnswerQuestion,
            AdmissionPipeline.SupportedTypeVersion,
            new SubjectRef(SubjectKinds.Execution, id),
            ExpectedRevision: execution.Revision,
            caller.Principal,
            caller.Tenant,
            executionId,
            new CorrelationId(correlationId),
            CausationId: null,
            new AnswerQuestionPayload(questionId, body.Answer ?? ""));

        var result = await pipeline.SubmitAsync(command, cancellation).ConfigureAwait(false);
        if (!result.Accepted && result.Rule == "question-not-answerable")
        {
            // Same status and body whether the question does not exist or the caller lacks its role (ADR-0056, AC-5).
            return Problem(StatusCodes.Status404NotFound, NotAnswerableMessage);
        }

        var visible = Visible(result.State, caller.Tenant.Value);
        if (result.Accepted && visible is { Phase: ExecutionPhase.Running } && worker is not null)
        {
            worker.TryResume(executionId);
        }

        var status = result.Accepted ? StatusCodes.Status200OK : StatusFor(result);
        return Results.Json(ToResponse(result, visible), Json, statusCode: status);
    }

    /// <summary>
    /// Why one step did what it did (Runtime §14): what it read, the offering it ran on and why, its commands with their
    /// admission decisions, and its gate results. It holds no prompt, answer or tool text. The work item is a query parameter
    /// because a split item's name contains a slash.
    /// </summary>
    private static async Task<IResult> ExplainStepAsync(
        string id, string? workItem, HttpRequest request, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store, CancellationToken cancellation)
    {
        var check = await access.CheckAsync(request.HttpContext, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            return Refuse(request.HttpContext, check);
        }

        var (state, refusal) = await ReadableAsync(id, caller, pipeline, store, cancellation).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (string.IsNullOrWhiteSpace(workItem))
        {
            return Problem(StatusCodes.Status400BadRequest, "Name the step to explain with the workItem query parameter.");
        }

        var events = await store.ExecutionEventsAsync(state!.Id, cancellationToken: cancellation).ConfigureAwait(false);
        // A command refused before its execution was read is kept in the tenant's log, not in the execution's (ADR-0004).
        var refused = await store.TenantRejectionsAsync(caller.Tenant, cancellation).ConfigureAwait(false);
        return StepExplainer.Explain(state, events, refused, workItem) is { } explanation
            ? Results.Json(explanation, Json)
            : Problem(StatusCodes.Status404NotFound, $"This execution has recorded nothing for a work item named '{workItem}'.");
    }

    /// <summary>
    /// Server-sent events for one execution, in sequence order. <paramref name="after"/>, or the
    /// Last-Event-ID header when the query is omitted, is the last sequence the caller already has.
    /// Events at or below that sequence are not sent again. The connection then stays open, sends
    /// events that commit later, and closes after the event that ends the execution (completed,
    /// failed or cancelled), so a caller can await the outcome. Rejections recorded after that stay
    /// readable from <c>/events</c>.
    /// </summary>
    private static async Task StreamEventsAsync(
        HttpContext context, string id, long? after, bool includeOutput, ApiAccess access, AdmissionPipeline pipeline, IExecutionStore store,
        IModelOutputRelay? relay, CancellationToken cancellation)
    {
        var response = context.Response;
        var check = await access.CheckAsync(context, cancellation).ConfigureAwait(false);
        if (check.Caller is not { } caller)
        {
            await Refuse(context, check).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var tenant = caller.Tenant.Value;

        if (!TryResumePosition(context.Request, after, out var position, out var positionError))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(new { message = positionError }, Json, cancellation);
            return;
        }

        var executionId = new ExecutionId(id);
        var (state, refusal) = await ReadableAsync(id, caller, pipeline, store, cancellation).ConfigureAwait(false);
        if (refusal is not null)
        {
            await refusal.ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        // Subscribe to the live output relay only after the access check succeeds (ADR-0057, AC-3).
        using var subscription = includeOutput && relay is not null ? relay.Subscribe(executionId) : null;

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers.Connection = "keep-alive";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        // Send headers before waiting for the next event so a resume from the tip of a quiet
        // execution is answered immediately (proxies otherwise time out with no response).
        await response.StartAsync(cancellation).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellation).ConfigureAwait(false);

        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (subscription is not null)
                {
                    await DrainOutputAsync(response, subscription, cancellation).ConfigureAwait(false);
                }

                // State first: the events read next include everything up to its revision.
                state = await store.FindExecutionAsync(executionId, cancellation).ConfigureAwait(false);
                if (state is null || state.Tenant.Value != tenant)
                {
                    break;
                }

                foreach (var item in await store.ExecutionEventsAsync(executionId, position, cancellation).ConfigureAwait(false))
                {
                    await WriteEventAsync(response, item, cancellation).ConfigureAwait(false);
                    position = item.Sequence;
                }

                if (subscription is not null)
                {
                    await DrainOutputAsync(response, subscription, cancellation).ConfigureAwait(false);
                }

                if (state.Phase.IsTerminal())
                {
                    break;
                }

                if (subscription is not null)
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    waitCts.CancelAfter(StreamPollInterval);
                    try
                    {
                        await subscription.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                    {
                    }
                }
                else
                {
                    await Task.Delay(StreamPollInterval, cancellation).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private static async Task DrainOutputAsync(HttpResponse response, IModelOutputSubscription subscription, CancellationToken cancellation)
    {
        while (subscription.Reader.TryRead(out var chunk))
        {
            switch (chunk)
            {
                case ModelOutputPart part:
                    // No 'id:' line so Last-Event-ID and 'after' keep counting execution events only (ADR-0057, decision 7).
                    var partPayload = JsonSerializer.Serialize(new
                    {
                        workItemName = part.Call.WorkItemName,
                        callKey = part.Call.CallKey,
                        attempt = part.Call.Attempt,
                        offset = part.Offset,
                        text = part.Text,
                    }, Json);
                    await response.WriteAsync("event: output\n", cancellation).ConfigureAwait(false);
                    await response.WriteAsync($"data: {partPayload}\n\n", cancellation).ConfigureAwait(false);
                    await response.Body.FlushAsync(cancellation).ConfigureAwait(false);
                    break;
                case ModelOutputReset reset:
                    var resetPayload = JsonSerializer.Serialize(new
                    {
                        workItemName = reset.Call.WorkItemName,
                        callKey = reset.Call.CallKey,
                        attempt = reset.Call.Attempt,
                    }, Json);
                    await response.WriteAsync("event: output-reset\n", cancellation).ConfigureAwait(false);
                    await response.WriteAsync($"data: {resetPayload}\n\n", cancellation).ConfigureAwait(false);
                    await response.Body.FlushAsync(cancellation).ConfigureAwait(false);
                    break;
            }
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

    private static async Task WriteEventAsync(HttpResponse response, EventEnvelope item, CancellationToken cancellation)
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
        state.Revision,
        state.Input,
        state.Package is { } package ? new PackageResponse(package.Identity, package.Version) : null,
        OutcomeReport.AcceptanceOf(state),
        OutcomeReport.OutcomeOf(state));

    private static string Describe(PackageRef? package) =>
        package is null ? "compiled source, not a package" : $"package {package.Identity} (version {package.Version})";

    private static async Task<IResult> CheckReadinessAsync(
        IExecutionStore store, Func<CancellationToken, Task<bool>>? readinessCheck, CancellationToken cancellation)
    {
        bool ready;
        try
        {
            if (readinessCheck is not null)
            {
                ready = await readinessCheck(cancellation).ConfigureAwait(false);
            }
            else
            {
                _ = await store.GetEpochAsync(cancellation).ConfigureAwait(false);
                ready = true;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            ready = false;
        }

        return ready
            ? Results.Json(new HealthResponse("ok"), Json, statusCode: StatusCodes.Status200OK)
            : Results.Json(new HealthResponse("unavailable"), Json, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult Problem(int status, string message) =>
        Results.Json(new { message }, Json, statusCode: status);

    private static string NewId(string prefix) => prefix + "-" + Guid.NewGuid().ToString("n");
}

public sealed record HealthResponse(string Status);

/// <summary>
/// <see cref="Input"/> is the application's input text. It is stored when the execution is
/// created; a repeated start of the same execution does not need it, and cannot change it.
/// </summary>
public sealed record StartExecutionRequest(
    string? IdempotencyKey,
    string? ExecutionId,
    string? ApplicationName,
    string? CorrelationId,
    string? CommandId,
    string? Input = null);

public sealed record AdmissionResponse(
    bool Accepted,
    bool Duplicate,
    string DecidingStage,
    string Rule,
    string? RejectionCode,
    string Message,
    ExecutionResponse? Execution,
    IReadOnlyList<StageResponse> Trace);

/// <param name="Package">The checked package the execution runs from, or null when its host compiled source (ADR-0045).</param>
/// <param name="Acceptance">How the outcome of an ended execution stands (ADR-0063, point 4), or null while it runs.</param>
/// <param name="Outcome">The outcome and the version that is it, or null when the execution recorded none.</param>
public sealed record ExecutionResponse(
    string Id, string Tenant, string ApplicationName, string Phase, long Revision, string Input, PackageResponse? Package = null,
    string? Acceptance = null, DeclaredOutcome? Outcome = null);

/// <summary>A package's identity, the SHA-256 of its lock, and its version (ADR-0045).</summary>
public sealed record PackageResponse(string Identity, string Version);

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

public sealed record QuestionListResponse(string ExecutionId, long Revision, IReadOnlyList<QuestionResponse> Questions);

public sealed record QuestionResponse(
    string Id,
    string WorkItemName,
    string Asker,
    string Text,
    IReadOnlyList<string> Choices,
    string Role,
    bool Answered,
    string? Answer = null,
    string? Answerer = null);

public sealed record AnswerQuestionRequest(
    string? Answer,
    string? IdempotencyKey = null,
    string? CommandId = null,
    string? CorrelationId = null);
