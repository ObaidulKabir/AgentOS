using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace AgentOS.Client;

/// <summary>How the client follows an event stream.</summary>
public sealed class AgentOsClientOptions
{
    /// <summary>Failed connections in a row, with no event between them, that are tried again before following gives up.</summary>
    public int MaxReconnects { get; init; } = 8;

    /// <summary>The longest wait before the first reconnect; it doubles with each further failure.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a stream may stay silent before it is opened again. The server sends nothing while an execution is only
    /// working, so a connection that died without closing looks the same as a quiet one.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Starts executions over the AgentOS REST API and awaits them. Safe for concurrent use. Refusals surface as
/// <see cref="AgentOsApiException"/> and its subclasses; network failures of single requests surface as
/// <see cref="HttpRequestException"/>, and a start that failed so may be sent again.
/// </summary>
public sealed class AgentOsClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly ITokenProvider? _tokens;
    private readonly AgentOsClientOptions _options;
    private readonly string _executions;

    /// <param name="http">Sends the requests; its <see cref="HttpClient.BaseAddress"/> is the API host. It is not disposed here.</param>
    /// <param name="tokens">Supplies bearer tokens; null only for a host in its local header mode.</param>
    /// <param name="options">How to follow event streams.</param>
    public AgentOsClient(HttpClient http, ITokenProvider? tokens, AgentOsClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        SecureTransport.Require(http.BaseAddress, "The HttpClient's BaseAddress");
        _http = http;
        _tokens = tokens;
        _options = options ?? new AgentOsClientOptions();
        _executions = http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/v1/executions";
    }

    /// <summary>
    /// Starts an execution and returns once it is admitted. Sending the same request again returns the same execution, with
    /// <see cref="StartResult.Duplicate"/> set.
    /// </summary>
    /// <exception cref="AgentOsApiException">The start was refused.</exception>
    public async Task<StartResult> StartAsync(StartRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, _executions) { Content = JsonContent.Create(request, options: Json) },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        var answer = await ReadAsync<Answer>(response, cancellationToken).ConfigureAwait(false);

        // The server knows the key but has no execution of this id: the key belongs to another start.
        var execution = answer.Execution ?? throw new CommandRejectedException(
            response.StatusCode, "Deduplication", "idempotency-key", "conflict", "The idempotency key was already used to start another execution.");
        return new StartResult(execution, answer.Duplicate, answer.DecidingStage ?? "", answer.Rule ?? "", answer.Trace ?? []);
    }

    /// <summary>Reads an execution as it is now.</summary>
    /// <exception cref="AgentOsApiException">The execution was not found, or may not be read.</exception>
    public async Task<Execution> GetExecutionAsync(string executionId, CancellationToken cancellationToken = default)
    {
        var uri = ExecutionUri(executionId);
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, uri), HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<Execution>(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads how an execution's outcome stands: its acceptance, the version that is the outcome, every criterion's result with its
    /// evidence, and the versions that fed it (ADR-0063). An execution without an outcome contract has a report too.
    /// </summary>
    /// <exception cref="AgentOsApiException">The execution was not found, or may not be read.</exception>
    public async Task<OutcomeReport> GetOutcomeAsync(string executionId, CancellationToken cancellationToken = default)
    {
        var uri = ExecutionUri(executionId) + "/outcome";
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, uri), HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<OutcomeReport>(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists an execution's questions visible to the caller (ADR-0056, decisions 13 and 14). Only questions whose role
    /// the caller holds are returned; questions for other roles are omitted by the server.
    /// </summary>
    /// <param name="executionId">The execution to inspect.</param>
    /// <param name="state">Optional filter: <c>open</c> (default), <c>pending</c>, <c>answered</c>, or <c>all</c>.</param>
    public async Task<QuestionList> ListQuestionsAsync(string executionId, string? state = null, CancellationToken cancellationToken = default)
    {
        var uri = ExecutionUri(executionId) + "/questions"
            + (string.IsNullOrWhiteSpace(state) ? "" : "?state=" + Uri.EscapeDataString(state));
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, uri), HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<QuestionList>(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists an execution's approval requests that the caller may decide (ADR-0056, decisions 13 and 14). Requests for a role
    /// the caller does not hold are left out by the server, so the caller learns nothing about them.
    /// </summary>
    /// <param name="executionId">The execution to inspect.</param>
    /// <param name="state">Optional filter: <c>pending</c> (default), <c>decided</c>, or <c>all</c>.</param>
    public async Task<ApprovalList> ListApprovalsAsync(string executionId, string? state = null, CancellationToken cancellationToken = default)
    {
        var uri = ExecutionUri(executionId) + "/approvals"
            + (string.IsNullOrWhiteSpace(state) ? "" : "?state=" + Uri.EscapeDataString(state));
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, uri), HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<ApprovalList>(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Approves or refuses a pending approval through admission as <c>DecideApproval</c> (ADR-0056, decisions 3 to 5 and 13).
    /// Approving re-admits the parked command from the permission stage; it takes effect only if it still passes.
    /// </summary>
    /// <exception cref="CommandRejectedException">The decision was refused, for example because it was already decided or has expired.</exception>
    /// <exception cref="AgentOsApiException">No approval with this id may be decided by the caller.</exception>
    public async Task<DecideApprovalResult> DecideApprovalAsync(
        string executionId, string approvalId, bool approved, string? reason = null, string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);
        var uri = ExecutionUri(executionId) + "/approvals/" + Uri.EscapeDataString(approvalId) + "/decision";
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? $"decide:{executionId}:{approvalId}:{Guid.NewGuid():n}" : idempotencyKey;
        var payload = new { approved, reason, idempotencyKey = key };
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload, options: Json) },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        var reply = await ReadAsync<Answer>(response, cancellationToken).ConfigureAwait(false);
        var execution = reply.Execution ?? throw new CommandRejectedException(
            response.StatusCode, "Deduplication", "idempotency-key", "conflict", "The idempotency key was already used for another command.");
        return new DecideApprovalResult(execution, reply.Duplicate, reply.DecidingStage ?? "", reply.Rule ?? "", reply.Trace ?? []);
    }

    /// <summary>
    /// Answers an open question on an execution through admission as <c>AnswerQuestion</c> (ADR-0056, decisions 10 and 13).
    /// </summary>
    public async Task<AnswerQuestionResult> AnswerQuestionAsync(
        string executionId, string questionId, string answer, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(questionId);
        ArgumentNullException.ThrowIfNull(answer);
        var uri = ExecutionUri(executionId) + "/questions/" + Uri.EscapeDataString(questionId) + "/answer";
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? $"answer:{executionId}:{questionId}:{Guid.NewGuid():n}" : idempotencyKey;
        var payload = new { answer, idempotencyKey = key };
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload, options: Json) },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        await ThrowIfRefusedAsync(response, cancellationToken).ConfigureAwait(false);
        var reply = await ReadAsync<Answer>(response, cancellationToken).ConfigureAwait(false);
        var execution = reply.Execution ?? throw new CommandRejectedException(
            response.StatusCode, "Deduplication", "idempotency-key", "conflict", "The idempotency key was already used for another command.");
        return new AnswerQuestionResult(execution, reply.Duplicate, reply.DecidingStage ?? "", reply.Rule ?? "", reply.Trace ?? []);
    }

    /// <summary>
    /// Follows an execution until it ends, whatever its outcome; a failed execution is a result here, not an exception.
    /// </summary>
    /// <param name="executionId">The execution to await.</param>
    /// <param name="onEvent">Called with each event once, in order.</param>
    /// <param name="after">The last sequence the caller already has; 0 for all events.</param>
    /// <param name="cancellationToken">Stops waiting; the execution goes on.</param>
    /// <exception cref="AgentOsApiException">The execution was not found, or may not be read.</exception>
    /// <exception cref="AgentOsConnectionException">The connection kept failing.</exception>
    public async Task<ExecutionOutcome> AwaitAsync(
        string executionId, Func<ExecutionEvent, CancellationToken, ValueTask>? onEvent = null, long after = 0, CancellationToken cancellationToken = default,
        OutputHandlers? output = null)
    {
        ExecutionEvent? end = null;
        var last = after;
        await foreach (var item in FollowAsync(executionId, after, cancellationToken, output).ConfigureAwait(false))
        {
            if (onEvent is not null)
            {
                await onEvent(item, cancellationToken).ConfigureAwait(false);
            }

            last = item.Sequence;
            end = item.EndsExecution ? item : null;
        }

        for (var failures = 0; ;)
        {
            Exception fault;
            try
            {
                return new ExecutionOutcome(await GetExecutionAsync(executionId, cancellationToken).ConfigureAwait(false), end);
            }
            catch (Exception ex) when (Transient.IsTransient(ex, cancellationToken))
            {
                fault = ex;
            }

            await BackOffAsync(++failures, last, fault, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The execution's events in order, from after <paramref name="after"/> until the event that ends it. A dropped
    /// connection is opened again from the last event received, so none is missed or repeated. When <paramref name="output"/>
    /// is supplied, the stream opts in with <c>?output=true</c> and raises live model output parts and resets apart from events
    /// (ADR-0057, decision 7).
    /// </summary>
    /// <exception cref="AgentOsApiException">The execution was not found, or may not be read.</exception>
    /// <exception cref="AgentOsConnectionException">The connection kept failing.</exception>
    public async IAsyncEnumerable<ExecutionEvent> FollowAsync(
        string executionId, long after = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default, OutputHandlers? output = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        var last = after;
        for (var failures = 0; ;)
        {
            Exception? fault = null;
            EventStream? stream = null;
            var opening = false;
            try
            {
                // An execution's revision is the sequence of its last event, so this caller has them all. A stream that merely
                // closed proves nothing: something between here and the server may have closed it early.
                if (last > 0 && await GetExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) is { HasEnded: true } ended && ended.Revision <= last)
                {
                    yield break;
                }

                opening = true;
                stream = await OpenAsync(executionId, last, includeOutput: output is not null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (Transient.IsTransient(ex, cancellationToken))
            {
                fault = ex;
                if (opening && last > 0 && ex is OperationCanceledException)
                {
                    // The server answered just now, and its stream sends nothing, not even headers, before the next event.
                    failures = 0;
                }
            }

            if (stream is not null)
            {
                await using (stream.ConfigureAwait(false))
                {
                    while (fault is null)
                    {
                        StreamItem? frame = null;
                        try
                        {
                            frame = await stream.NextItemAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (Transient.IsTransient(ex, cancellationToken))
                        {
                            fault = ex;
                            if (stream.WentIdle)
                            {
                                // The connection worked and nothing happened, which is not a failure.
                                failures = 0;
                            }

                            continue;
                        }

                        if (frame is null)
                        {
                            break;
                        }

                        if (frame.Part is { } part)
                        {
                            failures = 0;
                            if (output?.OnPart is { } onPart)
                            {
                                await onPart(part, cancellationToken).ConfigureAwait(false);
                            }

                            continue;
                        }

                        if (frame.Reset is { } reset)
                        {
                            failures = 0;
                            if (output?.OnReset is { } onReset)
                            {
                                await onReset(reset, cancellationToken).ConfigureAwait(false);
                            }

                            continue;
                        }

                        var item = frame.Event!;
                        if (item.Sequence <= last)
                        {
                            continue;
                        }

                        last = item.Sequence;
                        failures = 0;
                        yield return item;
                        if (item.EndsExecution)
                        {
                            yield break;
                        }
                    }
                }
            }

            await BackOffAsync(++failures, last, fault, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task BackOffAsync(int failures, long last, Exception? fault, CancellationToken cancellationToken)
    {
        if (failures > _options.MaxReconnects)
        {
            throw new AgentOsConnectionException($"The connection to AgentOS failed {failures} times in a row.", last, fault);
        }

        var delay = _options.ReconnectDelay * Math.Pow(2, Math.Min(failures - 1, 20));
        delay = delay < _options.MaxReconnectDelay ? delay : _options.MaxReconnectDelay;

        // Spread out, so clients cut off together do not all come back together.
        await Task.Delay(delay * (0.5 + (Random.Shared.NextDouble() / 2)), cancellationToken).ConfigureAwait(false);
    }

    private async Task<EventStream> OpenAsync(string executionId, long last, bool includeOutput, CancellationToken cancellationToken)
    {
        var uri = ExecutionUri(executionId) + "/events/stream" + (includeOutput ? "?output=true" : "");
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(_options.IdleTimeout);
        var response = await SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (last > 0)
                {
                    request.Headers.TryAddWithoutValidation("Last-Event-ID", last.ToString(CultureInfo.InvariantCulture));
                }

                return request;
            },
            HttpCompletionOption.ResponseHeadersRead,
            idle.Token).ConfigureAwait(false);
        try
        {
            await ThrowIfRefusedAsync(response, idle.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            return new EventStream(response, body, _options.IdleTimeout, cancellationToken);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private string ExecutionUri(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return _executions + "/" + Uri.EscapeDataString(executionId);
    }

    /// <summary>Sends with a token and, when the server says that token is invalid, once more with a new one.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        string? rejected = null;
        while (true)
        {
            using var request = create();
            string? token = null;
            if (_tokens is not null)
            {
                token = await _tokens.GetTokenAsync(rejected, cancellationToken).ConfigureAwait(false);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            var response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            var invalid = response.StatusCode == HttpStatusCode.Unauthorized
                && response.Headers.WwwAuthenticate.Any(challenge => challenge.Parameter?.Contains("invalid_token", StringComparison.Ordinal) == true);
            if (token is null || rejected is not null || !invalid)
            {
                return response;
            }

            response.Dispose();
            rejected = token;
        }
    }

    private static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        Answer? answer = null;
        try
        {
            answer = JsonSerializer.Deserialize<Answer>(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), Json);
        }
        catch (JsonException)
        {
            // A proxy's page or an empty body: the status still says what happened.
        }

        var status = response.StatusCode;
        var message = string.IsNullOrWhiteSpace(answer?.Message) ? response.ReasonPhrase ?? "No reason was given." : answer.Message;
        var stage = answer?.DecidingStage ?? status switch
        {
            HttpStatusCode.Unauthorized => RefusalStages.Authentication,
            HttpStatusCode.Forbidden => RefusalStages.Permission,
            HttpStatusCode.NotFound => RefusalStages.Lookup,
            >= HttpStatusCode.InternalServerError => RefusalStages.Host,
            _ => RefusalStages.Request,
        };
        throw status switch
        {
            HttpStatusCode.Unauthorized => new UnauthenticatedException(stage, answer?.Rule, answer?.RejectionCode, message),
            HttpStatusCode.Forbidden => new ForbiddenException(stage, answer?.Rule, answer?.RejectionCode, message),
            HttpStatusCode.NotFound => new NotFoundException(stage, answer?.Rule, answer?.RejectionCode, message),
            _ when answer?.DecidingStage is not null => new CommandRejectedException(status, stage, answer.Rule, answer.RejectionCode, message),
            _ => new AgentOsApiException(status, stage, null, null, message),
        };
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken).ConfigureAwait(false)
                ?? throw new AgentOsException("The server's answer was empty.");
        }
        catch (JsonException ex)
        {
            throw new AgentOsException("The server's answer is not one this client understands.", ex);
        }
    }

    /// <summary>The body of a start's answer, and of any refusal, where most members are missing.</summary>
    private sealed record Answer(
        bool Duplicate,
        string? DecidingStage,
        string? Rule,
        string? RejectionCode,
        string? Message,
        Execution? Execution,
        IReadOnlyList<AdmissionStageResult>? Trace);
}
