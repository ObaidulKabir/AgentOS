using System.Data;
using System.Text.Json;
using System.Reflection;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using Npgsql;

namespace AgentOS.Persistence;

/// <summary>
/// PostgreSQL implementation of <see cref="IExecutionStore"/>. One transaction writes the new
/// state, its event, and the idempotency record, or it writes nothing (ADR-0003). The row in
/// <c>kernel.lease</c> is the fencing token: a commit that captured an older epoch is rejected.
/// Every commit locks that row, so commits are serialized node-wide; tenant rejection sequences
/// and duplicate creates rely on that.
/// </summary>
public sealed class PostgresExecutionStore : IExecutionStore, ITimerStore, IExternalDelegationStore, IQuestionResumeStore, IApprovalRecoveryStore, IDisposable, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresExecutionStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A PostgreSQL connection string is required.", nameof(connectionString));
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>
    /// Opens a store, first bringing the kernel schema up to date: <c>0002</c> on an empty
    /// database, then each later migration whose additions are missing. A migration
    /// runner replaces this bootstrap later (db/migrations/README.md).
    /// </summary>
    public static async Task<PostgresExecutionStore> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await EnsureCurrentSchemaAsync(connectionString, cancellationToken).ConfigureAwait(false);
        return new PostgresExecutionStore(connectionString);
    }

    public static async Task EnsureCurrentSchemaAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await ApplyMigrationsAsync(connectionString, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies every missing migration in order and returns the filenames applied during this call.
    /// Running it against an already current database changes nothing and returns an empty list.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ApplyMigrationsAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A PostgreSQL connection string is required.", nameof(connectionString));

        var applied = new List<string>();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        async Task ApplyAsync(string file)
        {
            await RunMigrationAsync(connection, file, cancellationToken).ConfigureAwait(false);
            applied.Add(file);
        }

        if (await ScalarAsync(connection, "select to_regclass('kernel.lease')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0002_execution_log.sql").ConfigureAwait(false);
        else if (await ScalarAsync(connection, "select to_regclass('kernel.step')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0003_step_journal.sql").ConfigureAwait(false);

        const string inputColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'execution' and column_name = 'input'";
        if (await ScalarAsync(connection, inputColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0004_execution_input.sql").ConfigureAwait(false);

        const string moneyColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'reserved_usd'";
        if (await ScalarAsync(connection, moneyColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0006_model_call_money.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.agent_profile')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0007_reactions.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.allocation')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0008_allocation.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.capability_call')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0009_capability_call.sql").ConfigureAwait(false);

        const string turnColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'turn'";
        if (await ScalarAsync(connection, turnColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0010_model_call_turns.sql").ConfigureAwait(false);

        const string toolColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'tool_requests'";
        if (await ScalarAsync(connection, toolColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0011_model_call_tool_requests.sql").ConfigureAwait(false);

        const string versionColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'artifact' and column_name = 'content_hash'";
        if (await ScalarAsync(connection, versionColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0012_artifact_versions.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.interaction')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0013_directed_space.sql").ConfigureAwait(false);

        const string readsColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'reads'";
        if (await ScalarAsync(connection, readsColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0014_model_call_reads.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.verdict')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0015_quality_verdicts.sql").ConfigureAwait(false);

        const string stepInputsColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'step' and column_name = 'inputs'";
        if (await ScalarAsync(connection, stepInputsColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0016_step_inputs.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.split_item')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0017_work_splits.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.gate_verdict')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0018_gate_criteria.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.access_grant')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0019_access_registry.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.timer')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0020_timers.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.delegation')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0021_delegations.sql").ConfigureAwait(false);

        const string idempotencyExecutionColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'idempotency' and column_name = 'execution_id'";
        if (await ScalarAsync(connection, idempotencyExecutionColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0022_idempotency_execution_id.sql").ConfigureAwait(false);

        const string tokenColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'reserved_tokens'";
        if (await ScalarAsync(connection, tokenColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0023_model_call_tokens.sql").ConfigureAwait(false);

        const string packageColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'execution' and column_name = 'package_identity'";
        if (await ScalarAsync(connection, packageColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0024_execution_package.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.access_change')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0025_access_changes.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.external_delegation')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0026_external_delegations.sql").ConfigureAwait(false);

        const string progressColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'external_delegation' and column_name = 'task_id'";
        if (await ScalarAsync(connection, progressColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0027_external_delegation_progress.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.question')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0028_questions.sql").ConfigureAwait(false);

        const string questionResumeColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'execution' and column_name = 'question_resume_revision'";
        if (await ScalarAsync(connection, questionResumeColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0029_question_deadlines.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.approval')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0030_parked_approvals.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.outcome_verdict')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0033_outcomes.sql").ConfigureAwait(false);

        const string outcomeResultsColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'outcome_verdict' and column_name = 'results'";
        if (await ScalarAsync(connection, outcomeResultsColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0034_outcome_results.sql").ConfigureAwait(false);

        if (await ScalarAsync(connection, "select to_regclass('kernel.repair_item')::text", cancellationToken).ConfigureAwait(false) is not string)
            await ApplyAsync("0035_outcome_repairs.sql").ConfigureAwait(false);

        const string formatColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'artifact' and column_name = 'format'";
        if (await ScalarAsync(connection, formatColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0036_artifact_format.sql").ConfigureAwait(false);

        const string modelCallRequesterColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'requested_by'";
        if (await ScalarAsync(connection, modelCallRequesterColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0037_model_call_requester.sql").ConfigureAwait(false);

        const string sendingColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'capability_call' and column_name = 'sending'";
        if (await ScalarAsync(connection, sendingColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0038_tool_call_arguments.sql").ConfigureAwait(false);

        const string failureColumn =
            "select 1 from information_schema.columns where table_schema = 'kernel' and table_name = 'model_call' and column_name = 'failed_attempts'";
        if (await ScalarAsync(connection, failureColumn, cancellationToken).ConfigureAwait(false) is null)
            await ApplyAsync("0005_model_call_failures.sql").ConfigureAwait(false);

        return applied;
    }

    internal static async Task RecreateSchemaAsync(string connectionString)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using (var connection = await dataSource.OpenConnectionAsync().ConfigureAwait(false))
        await using (var drop = new NpgsqlCommand("drop schema if exists kernel cascade", connection))
            await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
        await EnsureCurrentSchemaAsync(connectionString).ConfigureAwait(false);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunMigrationAsync(NpgsqlConnection connection, string file, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReadMigration("AgentOS.Persistence." + file), connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> GetEpochAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select epoch from kernel.lease where id = 1", connection);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>Lease handoff. Commits that already read the previous epoch fail closed.</summary>
    public async Task AdvanceEpochAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("update kernel.lease set epoch = epoch + 1 where id = 1", connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // The revision and its journals must come from the same view for admission's optimistic checks.
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var state = await LoadStateAsync(connection, snapshot, id, cancellationToken).ConfigureAwait(false);
        await snapshot.CommitAsync(cancellationToken).ConfigureAwait(false);
        return state;
    }

    public async Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await LoadIdempotencyAsync(connection, null, tenant, idempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select event_id, type, type_version, subject_kind, subject_id, tenant, execution_id,
                   sequence, occurred_at, actor_id, actor_origin, correlation_id, causation_id, payload_json
            from kernel.execution_event
            where execution_id = $1 and sequence > $2
            order by sequence
            """,
            connection);
        command.Parameters.AddWithValue(id.Value);
        command.Parameters.AddWithValue(afterSequence);
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select event_id, type, type_version, subject_kind, subject_id, tenant, execution_id,
                   sequence, occurred_at, actor_id, actor_origin, correlation_id, causation_id, payload_json
            from kernel.tenant_rejection
            where tenant = $1
            order by sequence
            """,
            connection);
        command.Parameters.AddWithValue(tenant.Value);
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExecutionId>> ExecutionsWithExternalWorkAsync(
        TenantId tenant, string applicationName, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select distinct d.execution_id
            from kernel.external_delegation d join kernel.execution e on e.execution_id = d.execution_id
            where d.status in ('Requested', 'Sending', 'Running') and e.phase = 'Running' and e.tenant = $1 and e.application_name = $2
            order by d.execution_id
            limit $3
            """,
            connection);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(applicationName);
        command.Parameters.AddWithValue(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<ExecutionId>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            found.Add(new ExecutionId(reader.GetString(0)));
        return found;
    }

    public async Task<IReadOnlyList<DueTimer>> DueTimersAsync(
        TenantId tenant, string applicationName, DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select t.execution_id, t.name, t.purpose, t.due_at
            from kernel.timer t join kernel.execution e on e.execution_id = t.execution_id
            where t.status = 'Set' and t.due_at <= $1 and e.phase = 'Running' and e.tenant = $2 and e.application_name = $3
            order by t.due_at
            limit $4
            """,
            connection);
        command.Parameters.AddWithValue(now.ToUniversalTime());
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(applicationName);
        command.Parameters.AddWithValue(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var due = new List<DueTimer>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            due.Add(new DueTimer(new ExecutionId(reader.GetString(0)), new DurableTimer(reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3))));
        return due;
    }

    public async Task<IReadOnlyList<QuestionResume>> PendingQuestionResumesAsync(
        TenantId tenant, string applicationName, PackageRef? package, string? afterExecutionId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select e.execution_id, e.question_resume_revision, e.input, opened.actor_id, opened.actor_origin,
                   e.start_idempotency_key, opened.causation_id, opened.correlation_id
            from kernel.execution e
            join kernel.execution_event opened on opened.execution_id = e.execution_id and opened.sequence = 1
            where e.tenant = $1 and e.application_name = $2 and e.phase = 'Running'
                and e.question_resume_revision is not null and e.start_idempotency_key is not null
                and e.package_identity is not distinct from $3::text and e.package_version is not distinct from $4::text
                and e.execution_id > $5
            order by e.execution_id
            limit $6
            """, connection);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(applicationName);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)package?.Identity ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)package?.Version ?? DBNull.Value);
        command.Parameters.AddWithValue(afterExecutionId ?? "");
        command.Parameters.AddWithValue(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var pending = new List<QuestionResume>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            pending.Add(new QuestionResume(new ExecutionId(reader.GetString(0)), reader.GetInt64(1), reader.GetString(2),
                new Principal(new PrincipalId(reader.GetString(3)), Enum.Parse<CommandOrigin>(reader.GetString(4))),
                reader.GetString(5), reader.GetString(6), new CorrelationId(reader.GetString(7))));
        return pending;
    }

    public async Task AcknowledgeQuestionResumeAsync(ExecutionId execution, long throughRevision, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "update kernel.execution set question_resume_revision = null where execution_id = $1 and question_resume_revision <= $2", connection);
        command.Parameters.AddWithValue(execution.Value);
        command.Parameters.AddWithValue(throughRevision);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PendingApprovalResolution>> PendingApprovalResolutionsAsync(
        TenantId tenant, string applicationName, PackageRef? package, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            select a.execution_id, a.approval_id
            from kernel.approval a
            join kernel.execution e on e.execution_id = a.execution_id
            where e.tenant = $1 and e.application_name = $2 and e.phase = 'Running' and a.status in ('Approved', 'Refused')
                and e.package_identity is not distinct from $3::text and e.package_version is not distinct from $4::text
                and not exists (select 1 from kernel.idempotency i where i.tenant = e.tenant and i.key = a.resolution_key)
            order by a.deadline, a.execution_id, a.requested_revision
            limit $5
            """, connection);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(applicationName);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)package?.Identity ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)package?.Version ?? DBNull.Value);
        command.Parameters.AddWithValue(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<PendingApprovalResolution>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            found.Add(new PendingApprovalResolution(new ExecutionId(reader.GetString(0)), reader.GetString(1)));
        return found;
    }

    public async Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var lease = new NpgsqlCommand("select epoch from kernel.lease where id = 1 for update", connection, tx))
        {
            var epoch = (long)(await lease.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            if (epoch != expectedEpoch)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new CommitOutcome(CommitOutcomeKind.StaleEpoch, null, null);
            }
        }

        var existing = await LoadIdempotencyAsync(connection, tx, request.Idempotency.Tenant, request.Idempotency.Key, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var current = await LoadStateAsync(connection, tx, request.ExecutionId, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new CommitOutcome(CommitOutcomeKind.Duplicate, existing, current);
        }

        var outcome = await ApplyAsync(connection, tx, request, cancellationToken).ConfigureAwait(false);
        if (outcome.Kind != CommitOutcomeKind.Committed)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return outcome;
        }

        // The API already drains revision-fenced wakeups for people waiting on questions. A
        // finished approval uses the same durable wakeup so it can also continue after a restart.
        if (outcome.State is { Phase: ExecutionPhase.Running } runnable && ApprovalWakeup.IsDue(request))
        {
            await MarkQuestionResumeAsync(connection, tx, runnable.Id, runnable.Revision, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>
    /// Whether the database answers a trivial query within <paramref name="timeout"/>, for a host's readiness check.
    /// Never throws for an unreachable or slow database; it answers false.
    /// </summary>
    public async Task<bool> IsReachableAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(limit.Token).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("select 1", connection);
            return await command.ExecuteScalarAsync(limit.Token).ConfigureAwait(false) is 1;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    public void Dispose() => _dataSource.Dispose();

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private static async Task<CommitOutcome> ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CommitRequest request, CancellationToken ct)
    {
        switch (request)
        {
            case CreateExecutionCommit create:
                if (await LoadStateAsync(connection, tx, create.ExecutionId, ct).ConfigureAwait(false) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.execution (execution_id, tenant, application_name, phase, revision, input, package_identity, package_version, start_idempotency_key,
                        outcome_name, outcome_work_item, outcome_contract, outcome_max_repairs)
                    values ($1, $2, $3, $4, 1, $5, $6, $7, $8, $9, $10, $11, $12)
                    """,
                    create.ExecutionId.Value, create.Tenant.Value, create.ApplicationName, nameof(ExecutionPhase.Running), create.Input,
                    (object?)create.Package?.Identity ?? DBNull.Value, (object?)create.Package?.Version ?? DBNull.Value, create.Idempotency.Key,
                    create.Outcome?.Name, create.Outcome?.WorkItemName, create.Outcome?.Contract, create.Outcome?.MaxRepairs ?? 0).ConfigureAwait(false);
                await InsertEventAsync(connection, tx, "kernel.execution_event", create.Tenant, create.ExecutionId, 1, create.Event, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, create, ct).ConfigureAwait(false);

            case ApplyTransitionCommit apply:
                var running = await LockExecutionAsync(connection, tx, apply.ExecutionId, ct).ConfigureAwait(false);
                if (running is null || running.Tenant != apply.Tenant || running.Revision != apply.ExpectedRevision || running.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await AdvanceAsync(connection, tx, apply, apply.Phase, running.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, apply, ct).ConfigureAwait(false);

            case BudgetThresholdCommit threshold:
                var spending = await LockExecutionAsync(connection, tx, threshold.ExecutionId, ct).ConfigureAwait(false);
                if (spending is null || spending.Tenant != threshold.Tenant || spending.Revision != threshold.ExpectedRevision
                    || spending.Phase != ExecutionPhase.Running || spending.BudgetThresholdReached)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.execution set budget_threshold_reached = true where execution_id = $1",
                    threshold.ExecutionId.Value).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, threshold, spending.Phase, spending.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, threshold, ct).ConfigureAwait(false);

            case SwitchAgentProfileCommit switching:
                var current = await LockExecutionAsync(connection, tx, switching.ExecutionId, ct).ConfigureAwait(false);
                if (current is null || current.Tenant != switching.Tenant || current.Revision != switching.ExpectedRevision
                    || current.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.agent_profile (execution_id, agent, profile) values ($1, $2, $3)
                    on conflict (execution_id, agent) do update set profile = excluded.profile
                    """,
                    switching.ExecutionId.Value, switching.Selection.Agent, switching.Selection.Profile).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, switching, current.Phase, current.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, switching, ct).ConfigureAwait(false);

            case AllocationCommit allocation:
                var allocating = await LockExecutionAsync(connection, tx, allocation.ExecutionId, ct).ConfigureAwait(false);
                if (allocating is null || allocating.Tenant != allocation.Tenant || allocating.Revision != allocation.ExpectedRevision
                    || allocating.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                if (allocation.Allocation is { } chosen)
                {
                    await ExecuteAsync(connection, tx, ct,
                        """
                        insert into kernel.allocation (execution_id, work_item_name, profile, offering_id) values ($1, $2, $3, $4)
                        on conflict (execution_id, work_item_name) do update set profile = excluded.profile, offering_id = excluded.offering_id
                        """,
                        allocation.ExecutionId.Value, chosen.WorkItemName, chosen.Profile, chosen.OfferingId).ConfigureAwait(false);
                }

                await AdvanceAsync(connection, tx, allocation, allocating.Phase, allocating.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, allocation, ct).ConfigureAwait(false);

            case RunCommandCommit runCommand:
                var runningCommand = await LockExecutionAsync(connection, tx, runCommand.ExecutionId, ct).ConfigureAwait(false);
                if (runningCommand is null || runningCommand.Tenant != runCommand.Tenant || runningCommand.Revision != runCommand.ExpectedRevision
                    || runningCommand.Phase != ExecutionPhase.Running
                    || (runCommand.Call is { } newCall && runningCommand.CapabilityCallOf(newCall.WorkItemName, newCall.IdempotencyKey) is not null))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                if (runCommand.Call is { } requested)
                    await ExecuteAsync(connection, tx, ct,
                        """
                        insert into kernel.capability_call (execution_id, ordinal, work_item_name, capability, effect_class, idempotency_key, status, body)
                        values ($1, $2, $3, $4, $5, $6, $7, $8)
                        """,
                        runCommand.ExecutionId.Value, (runningCommand.CapabilityCalls?.Count ?? 0) + 1, requested.WorkItemName, requested.Capability,
                        requested.EffectClass, requested.IdempotencyKey, requested.Status, requested.Body).ConfigureAwait(false);

                await AdvanceAsync(connection, tx, runCommand, runningCommand.Phase, runningCommand.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, runCommand, ct).ConfigureAwait(false);

            case InvokeCapabilityCommit invoke:
                var invoking = await LockExecutionAsync(connection, tx, invoke.ExecutionId, ct).ConfigureAwait(false);
                if (invoking is null || invoking.Tenant != invoke.Tenant || invoking.Revision != invoke.ExpectedRevision
                    || invoking.Phase != ExecutionPhase.Running
                    || invoking.CapabilityCallOf(invoke.Call.WorkItemName, invoke.Call.IdempotencyKey) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.capability_call (execution_id, ordinal, work_item_name, capability, effect_class, idempotency_key, status, body, arguments_json, sending)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
                    """,
                    invoke.ExecutionId.Value, (invoking.CapabilityCalls?.Count ?? 0) + 1, invoke.Call.WorkItemName, invoke.Call.Capability,
                    invoke.Call.EffectClass, invoke.Call.IdempotencyKey, invoke.Call.Status, invoke.Call.Body, invoke.Call.ArgumentsJson, invoke.Call.Sending).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, invoke, invoking.Phase, invoking.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, invoke, ct).ConfigureAwait(false);

            case BeginCapabilityInvocationCommit begin:
                var starting = await LockExecutionAsync(connection, tx, begin.ExecutionId, ct).ConfigureAwait(false);
                if (starting is null || starting.Tenant != begin.Tenant || starting.Revision != begin.ExpectedRevision
                    || starting.Phase != ExecutionPhase.Running
                    || starting.CapabilityCallOf(begin.WorkItemName, begin.IdempotencyKey) is not { Status: null, Sending: false })
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.capability_call set sending = true where execution_id = $1 and work_item_name = $2 and idempotency_key = $3",
                    begin.ExecutionId.Value, begin.WorkItemName, begin.IdempotencyKey).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, begin, starting.Phase, starting.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, begin, ct).ConfigureAwait(false);

            case CompleteCapabilityInvocationCommit answer:
                var answering = await LockExecutionAsync(connection, tx, answer.ExecutionId, ct).ConfigureAwait(false);
                var journaled = answering?.CapabilityCallOf(answer.WorkItemName, answer.IdempotencyKey);
                if (answering is null || answering.Tenant != answer.Tenant || answering.Revision != answer.ExpectedRevision
                    || answering.Phase != ExecutionPhase.Running || journaled is null || journaled.Status is not null
                    || journaled.Capability != answer.Capability)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.capability_call set status = $1, body = $2 where execution_id = $3 and work_item_name = $4 and idempotency_key = $5",
                    answer.Status, answer.Body, answer.ExecutionId.Value, answer.WorkItemName, answer.IdempotencyKey).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, answer, answering.Phase, answering.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, answer, ct).ConfigureAwait(false);

            case ProposeSplitCommit splitCommit:
                var splitting = await LockExecutionAsync(connection, tx, splitCommit.ExecutionId, ct).ConfigureAwait(false);
                if (splitting is null || splitting.Tenant != splitCommit.Tenant || splitting.Revision != splitCommit.ExpectedRevision
                    || splitting.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var splitOrdinal = splitting.SplitItems?.Count ?? 0;
                foreach (var splitItem in splitCommit.Items)
                {
                    splitOrdinal++;
                    await ExecuteAsync(connection, tx, ct,
                        """
                        insert into kernel.split_item (execution_id, ordinal, work_item_name, parent, depth, agent, instruction, after_items)
                        values ($1, $2, $3, $4, $5, $6, $7, $8)
                        """,
                        splitCommit.ExecutionId.Value, splitOrdinal, splitItem.WorkItemName, splitItem.Parent, splitItem.Depth, splitItem.Agent,
                        splitItem.Instruction, JsonSerializer.Serialize(splitItem.After)).ConfigureAwait(false);
                }

                await AdvanceAsync(connection, tx, splitCommit, splitting.Phase, splitting.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, splitCommit, ct).ConfigureAwait(false);

            case ProposeRepairCommit repairCommit:
                var repairing = await LockExecutionAsync(connection, tx, repairCommit.ExecutionId, ct).ConfigureAwait(false);
                if (repairing is null || repairing.Tenant != repairCommit.Tenant || repairing.Revision != repairCommit.ExpectedRevision
                    || repairing.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var repair = repairCommit.Repair;
                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.repair_item (execution_id, round, work_item_name, target, kind, agent, answers_version, answers_hash, criteria)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                    """,
                    repairCommit.ExecutionId.Value, repair.Round, repair.WorkItemName, repair.Target, repair.Kind, repair.Agent,
                    repair.Answers.Version, repair.Answers.ContentHash, JsonSerializer.Serialize(repair.Criteria)).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, repairCommit, repairing.Phase, repairing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, repairCommit, ct).ConfigureAwait(false);

            case DelegateCommit delegateCommit:
                var delegating = await LockExecutionAsync(connection, tx, delegateCommit.ExecutionId, ct).ConfigureAwait(false);
                if (delegating is null || delegating.Tenant != delegateCommit.Tenant || delegating.Revision != delegateCommit.ExpectedRevision
                    || delegating.Phase != ExecutionPhase.Running || delegating.PendingDelegationOf(delegateCommit.Link.WorkItemName) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var delegated = delegateCommit.Link;
                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.delegation (execution_id, ordinal, work_item_name, delegator, delegatee, depth, status, handoff)
                    values ($1, $2, $3, $4, $5, $6, $7, $8)
                    """,
                    delegateCommit.ExecutionId.Value, (delegating.Delegations?.Count ?? 0) + 1, delegated.WorkItemName, delegated.From,
                    delegated.To, delegated.Depth, delegated.Status.ToString(), JsonSerializer.Serialize(delegated.Handoff)).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, delegateCommit, delegating.Phase, delegating.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, delegateCommit, ct).ConfigureAwait(false);

            case DelegateExternalCommit external:
                var handing = await LockExecutionAsync(connection, tx, external.ExecutionId, ct).ConfigureAwait(false);
                if (handing is null || handing.Tenant != external.Tenant || handing.Revision != external.ExpectedRevision
                    || handing.Phase != ExecutionPhase.Running || handing.OpenExternalDelegationOf(external.Delegation.WorkItemName) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var handed = external.Delegation;
                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.external_delegation (execution_id, ordinal, work_item_name, delegator, agent, skill, card_hash, reserved_usd, status)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                    """,
                    external.ExecutionId.Value, (handing.ExternalDelegations?.Count ?? 0) + 1, handed.WorkItemName, handed.From, handed.Agent,
                    handed.Skill, handed.CardHash, handed.ReservedUsd, handed.Status.ToString()).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, external, handing.Phase, handing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, external, ct).ConfigureAwait(false);

            case RecordExternalDelegationCommit recordedExternal:
                var following = await LockExecutionAsync(connection, tx, recordedExternal.ExecutionId, ct).ConfigureAwait(false);
                if (following is null || following.Tenant != recordedExternal.Tenant || following.Revision != recordedExternal.ExpectedRevision
                    || following.Phase != ExecutionPhase.Running
                    || following.OpenExternalDelegationIndex(recordedExternal.Delegation.WorkItemName) != recordedExternal.Index)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var progressed = recordedExternal.Delegation;
                await ExecuteAsync(connection, tx, ct,
                    "update kernel.external_delegation set status = $1, task_id = $2, task_state = $3, reason = $4 where execution_id = $5 and ordinal = $6",
                    progressed.Status.ToString(), (object?)progressed.TaskId ?? DBNull.Value, (object?)progressed.TaskState ?? DBNull.Value,
                    (object?)progressed.Reason ?? DBNull.Value, recordedExternal.ExecutionId.Value, recordedExternal.Index + 1).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, recordedExternal, following.Phase, following.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, recordedExternal, ct).ConfigureAwait(false);

            case AskQuestionCommit asked:
                var asking = await LockExecutionAsync(connection, tx, asked.ExecutionId, ct).ConfigureAwait(false);
                var question = asked.Question;
                if (asking is null || asking.Tenant != asked.Tenant || asking.Revision != asked.ExpectedRevision
                    || asking.Phase != ExecutionPhase.Running || asking.QuestionNamed(question.Id) is not null
                    || asking.QuestionOf(question.WorkItemName, question.CallKey) is not null || asking.TimerNamed(asked.Deadline.Name) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.question
                        (execution_id, question_id, asked_revision, work_item_name, call_key, asker, question_text, choices, answer_role)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                    """,
                    asked.ExecutionId.Value, question.Id, asking.Revision + 1, question.WorkItemName, question.CallKey,
                    question.Asker, question.Text, question.Choices.ToArray(), question.Role).ConfigureAwait(false);
                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.timer (execution_id, ordinal, name, purpose, due_at, status) values ($1, $2, $3, $4, $5, $6)",
                    asked.ExecutionId.Value, (asking.Timers?.Count ?? 0) + 1, asked.Deadline.Name, asked.Deadline.Purpose,
                    asked.Deadline.DueAt, asked.Deadline.Status.ToString()).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, asked, asking.Phase, asking.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, asked, ct).ConfigureAwait(false);

            case ParkApprovalCommit parked:
                var parking = await LockExecutionAsync(connection, tx, parked.ExecutionId, ct).ConfigureAwait(false);
                var approval = parked.Approval;
                if (parking is null || parking.Tenant != parked.Tenant || parking.Revision != parked.ExpectedRevision
                    || parking.Phase != ExecutionPhase.Running || parking.ApprovalNamed(approval.Id) is not null
                    || parking.TimerNamed(parked.Deadline.Name) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.approval (execution_id, approval_id, requested_revision, command_json, command_hash, resolution_key,
                        stage, rule, role, status, used, deadline)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
                    """,
                    parked.ExecutionId.Value, approval.Id, parking.Revision + 1, ParkedCommandJson.Write(approval.Command),
                    approval.CommandHash, approval.ResolutionKey, approval.Stage, approval.Rule, approval.Role, approval.Status.ToString(),
                    approval.Used, parked.Deadline.DueAt).ConfigureAwait(false);
                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.timer (execution_id, ordinal, name, purpose, due_at, status) values ($1, $2, $3, $4, $5, $6)",
                    parked.ExecutionId.Value, (parking.Timers?.Count ?? 0) + 1, parked.Deadline.Name, parked.Deadline.Purpose,
                    parked.Deadline.DueAt, parked.Deadline.Status.ToString()).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, parked, parking.Phase, parking.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, parked, ct).ConfigureAwait(false);

            case DecideApprovalCommit decided:
                var deciding = await LockExecutionAsync(connection, tx, decided.ExecutionId, ct).ConfigureAwait(false);
                if (deciding is null || deciding.Tenant != decided.Tenant || deciding.Revision != decided.ExpectedRevision
                    || deciding.Phase != ExecutionPhase.Running || deciding.ApprovalNamed(decided.ApprovalId) is not { IsPending: true } pendingApproval
                    || pendingApproval.Deadline <= decided.Event.OccurredAt)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.approval set status = $1, decider = $2, reason = $3::text, used = $4 where execution_id = $5 and approval_id = $6",
                    decided.Status.ToString(), decided.Decider, decided.Reason, decided.Used, decided.ExecutionId.Value, decided.ApprovalId).ConfigureAwait(false);
                await ExecuteAsync(connection, tx, ct,
                    "update kernel.timer set status = $1 where execution_id = $2 and name = $3 and purpose = $4 and status = $5",
                    TimerStatus.Cancelled.ToString(), decided.ExecutionId.Value, pendingApproval.DeadlineTimerName,
                    TimerPurposes.ApprovalExpiry, TimerStatus.Set.ToString()).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, decided, deciding.Phase, deciding.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, decided, ct).ConfigureAwait(false);

            case AnswerQuestionCommit answered:
                var questioning = await LockExecutionAsync(connection, tx, answered.ExecutionId, ct).ConfigureAwait(false);
                if (questioning is null || questioning.Tenant != answered.Tenant || questioning.Revision != answered.ExpectedRevision
                    || questioning.Phase != ExecutionPhase.Running
                    || questioning.QuestionNamed(answered.QuestionId) is not { IsAnswered: false } openQuestion
                    || (questioning.TimerNamed(openQuestion.DeadlineTimerName) is { Purpose: TimerPurposes.QuestionExpiry } deadline
                        && (deadline.Status == TimerStatus.Fired || deadline.DueAt <= answered.Event.OccurredAt)))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.question set answer = $1, answerer = $2 where execution_id = $3 and question_id = $4",
                    answered.Answer, answered.Answerer, answered.ExecutionId.Value, answered.QuestionId).ConfigureAwait(false);
                await ExecuteAsync(connection, tx, ct,
                    "update kernel.timer set status = $1 where execution_id = $2 and name = $3 and purpose = $4 and status = $5",
                    TimerStatus.Cancelled.ToString(), answered.ExecutionId.Value, openQuestion.DeadlineTimerName,
                    TimerPurposes.QuestionExpiry, TimerStatus.Set.ToString()).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, answered, questioning.Phase, questioning.Revision + 1, ct).ConfigureAwait(false);
                await MarkQuestionResumeAsync(connection, tx, answered.ExecutionId, questioning.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, answered, ct).ConfigureAwait(false);

            case AcceptDelegationCommit acceptCommit:
                var accepting = await LockExecutionAsync(connection, tx, acceptCommit.ExecutionId, ct).ConfigureAwait(false);
                if (accepting is null || accepting.Tenant != acceptCommit.Tenant || accepting.Revision != acceptCommit.ExpectedRevision
                    || accepting.Phase != ExecutionPhase.Running || accepting.PendingDelegationOf(acceptCommit.WorkItemName) is null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.delegation set status = $1 where execution_id = $2 and work_item_name = $3 and status = $4",
                    DelegationStatus.Accepted.ToString(), acceptCommit.ExecutionId.Value, acceptCommit.WorkItemName, DelegationStatus.Proposed.ToString()).ConfigureAwait(false);
                await ExecuteAsync(connection, tx, ct,
                    "update kernel.step set agent = $1 where execution_id = $2 and work_item_name = $3 and outcome is null",
                    acceptCommit.Delegatee, acceptCommit.ExecutionId.Value, acceptCommit.WorkItemName).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, acceptCommit, accepting.Phase, accepting.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, acceptCommit, ct).ConfigureAwait(false);

            case RecordArtifactIntegrityFailureCommit integrityCommit:
                var integrityLocked = await LockExecutionAsync(connection, tx, integrityCommit.ExecutionId, ct).ConfigureAwait(false);
                if (integrityLocked is null || integrityLocked.Tenant != integrityCommit.Tenant || integrityLocked.Revision != integrityCommit.ExpectedRevision
                    || integrityLocked.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await AdvanceAsync(connection, tx, integrityCommit, integrityLocked.Phase, integrityLocked.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, integrityCommit, ct).ConfigureAwait(false);

            case RecordGateVerdictCommit gateCommit:
                var gating = await LockExecutionAsync(connection, tx, gateCommit.ExecutionId, ct).ConfigureAwait(false);
                if (gating is null || gating.Tenant != gateCommit.Tenant || gating.Revision != gateCommit.ExpectedRevision
                    || gating.Phase != ExecutionPhase.Running
                    || gating.GateVerdictOf(gateCommit.Verdict.WorkItemName, gateCommit.Verdict.Draft) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.gate_verdict (execution_id, work_item_name, draft, contract, outcome, not_passed) values ($1, $2, $3, $4, $5, $6)",
                    gateCommit.ExecutionId.Value, gateCommit.Verdict.WorkItemName, gateCommit.Verdict.Draft, gateCommit.Verdict.Contract,
                    gateCommit.Verdict.Outcome, JsonSerializer.Serialize(gateCommit.Verdict.NotPassed)).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, gateCommit, gating.Phase, gating.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, gateCommit, ct).ConfigureAwait(false);

            case RecordOutcomeVerdictCommit outcomeCommit:
                var judgedOutcome = await LockExecutionAsync(connection, tx, outcomeCommit.ExecutionId, ct).ConfigureAwait(false);
                if (judgedOutcome is null || judgedOutcome.Tenant != outcomeCommit.Tenant || judgedOutcome.Revision != outcomeCommit.ExpectedRevision
                    || judgedOutcome.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var outcomeVerdict = outcomeCommit.Verdict;
                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.outcome_verdict (execution_id, ordinal, work_item_name, version, content_hash, contract, outcome, not_passed, results) values ($1, $2, $3, $4, $5, $6, $7, $8, $9)",
                    outcomeCommit.ExecutionId.Value, (judgedOutcome.OutcomeVerdicts?.Count ?? 0) + 1, outcomeVerdict.Artifact.WorkItemName, outcomeVerdict.Artifact.Version,
                    outcomeVerdict.Artifact.ContentHash, outcomeVerdict.Contract, outcomeVerdict.Outcome, JsonSerializer.Serialize(outcomeVerdict.NotPassed),
                    JsonSerializer.Serialize(outcomeVerdict.Results)).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, outcomeCommit, judgedOutcome.Phase, judgedOutcome.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, outcomeCommit, ct).ConfigureAwait(false);

            case RecordQualityVerdictCommit verdictCommit:
                var judging = await LockExecutionAsync(connection, tx, verdictCommit.ExecutionId, ct).ConfigureAwait(false);
                if (judging is null || judging.Tenant != verdictCommit.Tenant || judging.Revision != verdictCommit.ExpectedRevision
                    || judging.Phase != ExecutionPhase.Running
                    || judging.VerdictOf(verdictCommit.Verdict.WorkItemName, verdictCommit.Verdict.Draft, verdictCommit.Verdict.Criterion) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var judged = verdictCommit.Verdict;
                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.verdict (execution_id, work_item_name, draft, criterion, outcome, mandatory, score, confidence, rationale, evidence) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
                    verdictCommit.ExecutionId.Value, judged.WorkItemName, judged.Draft, judged.Criterion, judged.Outcome, judged.Mandatory,
                    judged.Score, judged.Confidence, judged.Rationale, JsonSerializer.Serialize(judged.Evidence)).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, verdictCommit, judging.Phase, judging.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, verdictCommit, ct).ConfigureAwait(false);

            case DefineSpaceCommit define:
                var defining = await LockExecutionAsync(connection, tx, define.ExecutionId, ct).ConfigureAwait(false);
                if (defining is null || defining.Tenant != define.Tenant || defining.Revision != define.ExpectedRevision
                    || defining.Phase != ExecutionPhase.Running || defining.SpaceNamed(define.Space.Name) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.space (execution_id, name, pattern, members) values ($1, $2, $3, $4)",
                    define.ExecutionId.Value, define.Space.Name, define.Space.Pattern, JsonSerializer.Serialize(define.Space.Members)).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, define, defining.Phase, defining.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, define, ct).ConfigureAwait(false);

            case PostInteractionCommit post:
                var posting = await LockExecutionAsync(connection, tx, post.ExecutionId, ct).ConfigureAwait(false);
                if (posting is null || posting.Tenant != post.Tenant || posting.Revision != post.ExpectedRevision
                    || posting.Phase != ExecutionPhase.Running || posting.SpaceNamed(post.Interaction.Space) is null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var interactionNumber = (posting.Interactions ?? []).Count(interaction => interaction.Space == post.Interaction.Space) + 1;
                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.interaction (execution_id, space_name, sequence, sender, recipient, kind, content, artifact_work_item, artifact_version, artifact_hash)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
                    """,
                    post.ExecutionId.Value, post.Interaction.Space, interactionNumber, post.Interaction.Sender, post.Interaction.Recipient,
                    post.Interaction.Kind, post.Interaction.Content, post.Interaction.Artifact?.WorkItemName, post.Interaction.Artifact?.Version,
                    post.Interaction.Artifact?.ContentHash).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, post, posting.Phase, posting.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, post, ct).ConfigureAwait(false);

            case BeginModelCallCommit begin:
                var beginning = await LockExecutionAsync(connection, tx, begin.ExecutionId, ct).ConfigureAwait(false);
                if (beginning is null || beginning.Tenant != begin.Tenant || beginning.Revision != begin.ExpectedRevision
                    || beginning.Phase != ExecutionPhase.Running
                    || !beginning.AcceptsTurn(begin.Call.WorkItemName, begin.Call.Turn))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.model_call (execution_id, ordinal, work_item_name, offering_id, idempotency_key, content, reserved_usd, turn, inputs, reads, reserved_tokens, requested_by)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
                    """,
                    begin.ExecutionId.Value, beginning.ModelCalls.Count + 1, begin.Call.WorkItemName, begin.Call.OfferingId, begin.Call.IdempotencyKey, begin.Call.Content, begin.Call.ReservedUsd, begin.Call.Turn,
                    begin.Call.Inputs is { Count: > 0 } inputs ? JsonSerializer.Serialize(inputs) : null,
                    begin.Call.Reads is { Count: > 0 } reads ? JsonSerializer.Serialize(reads) : null,
                    begin.Call.ReservedTokens, begin.Call.RequestedBy?.Value).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, begin, beginning.Phase, beginning.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, begin, ct).ConfigureAwait(false);

            case CompleteModelCallCommit complete:
                var completing = await LockExecutionAsync(connection, tx, complete.ExecutionId, ct).ConfigureAwait(false);
                var open = completing?.ModelCallOf(complete.WorkItemName);
                if (completing is null || completing.Tenant != complete.Tenant || completing.Revision != complete.ExpectedRevision
                    || completing.Phase != ExecutionPhase.Running || open is null || open.Content is not null || open.OfferingId != complete.OfferingId)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.model_call set content = $1, actual_usd = $2, tool_requests = $3, actual_tokens = $4 where execution_id = $5 and work_item_name = $6 and turn = $7",
                    complete.Content, complete.ActualUsd, ToolRequestsJson(complete.ToolRequests), complete.ActualTokens, complete.ExecutionId.Value, complete.WorkItemName, open.Turn).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, complete, completing.Phase, completing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, complete, ct).ConfigureAwait(false);

            case RecordModelCallFailureCommit failure:
                var failing = await LockExecutionAsync(connection, tx, failure.ExecutionId, ct).ConfigureAwait(false);
                var failingCall = failing?.ModelCallOf(failure.WorkItemName);
                if (failing is null || failing.Tenant != failure.Tenant || failing.Revision != failure.ExpectedRevision
                    || failing.Phase != ExecutionPhase.Running || failingCall is null || failingCall.Content is not null
                    || failingCall.FailedAttempts + 1 != failure.FailedAttempts)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.model_call set failed_attempts = $1, last_failure = $2 where execution_id = $3 and work_item_name = $4 and turn = $5",
                    failure.FailedAttempts, failure.LastFailure, failure.ExecutionId.Value, failure.WorkItemName, failingCall.Turn).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, failure, failing.Phase, failing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, failure, ct).ConfigureAwait(false);

            case BeginStepCommit beginStep:
                var stepping = await LockExecutionAsync(connection, tx, beginStep.ExecutionId, ct).ConfigureAwait(false);
                if (stepping is null || stepping.Tenant != beginStep.Tenant || stepping.Revision != beginStep.ExpectedRevision
                    || stepping.Phase != ExecutionPhase.Running
                    || stepping.Steps.Any(s => s.WorkItemName == beginStep.Step.WorkItemName))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.step (execution_id, ordinal, work_item_name, step_number, outcome, inputs, agent)
                    values ($1, $2, $3, $4, $5, $6, $7)
                    """,
                    beginStep.ExecutionId.Value, stepping.Steps.Count + 1, beginStep.Step.WorkItemName, beginStep.Step.Number, beginStep.Step.Outcome,
                    beginStep.Step.Inputs is null ? null : JsonSerializer.Serialize(beginStep.Step.Inputs), beginStep.Step.Agent).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, beginStep, stepping.Phase, stepping.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, beginStep, ct).ConfigureAwait(false);

            case CompleteStepCommit completeStep:
                var closing = await LockExecutionAsync(connection, tx, completeStep.ExecutionId, ct).ConfigureAwait(false);
                var openStep = closing?.Steps.FirstOrDefault(s => s.WorkItemName == completeStep.WorkItemName);
                if (closing is null || closing.Tenant != completeStep.Tenant || closing.Revision != completeStep.ExpectedRevision
                    || closing.Phase != ExecutionPhase.Running || openStep is null || openStep.Outcome is not null
                    || !closing.HasPublished(completeStep.WorkItemName))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.step set outcome = $1 where execution_id = $2 and work_item_name = $3",
                    completeStep.Outcome, completeStep.ExecutionId.Value, completeStep.WorkItemName).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, completeStep, closing.Phase, closing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, completeStep, ct).ConfigureAwait(false);

            case SetTimerCommit setTimer:
                var timing = await LockExecutionAsync(connection, tx, setTimer.ExecutionId, ct).ConfigureAwait(false);
                if (timing is null || timing.Tenant != setTimer.Tenant || timing.Revision != setTimer.ExpectedRevision
                    || timing.Phase != ExecutionPhase.Running || timing.TimerNamed(setTimer.Timer.Name) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "insert into kernel.timer (execution_id, ordinal, name, purpose, due_at, status) values ($1, $2, $3, $4, $5, $6)",
                    setTimer.ExecutionId.Value, (timing.Timers?.Count ?? 0) + 1, setTimer.Timer.Name, setTimer.Timer.Purpose,
                    setTimer.Timer.DueAt, setTimer.Timer.Status.ToString()).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, setTimer, timing.Phase, timing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, setTimer, ct).ConfigureAwait(false);

            case EndTimerCommit endTimer:
                var waiting = await LockExecutionAsync(connection, tx, endTimer.ExecutionId, ct).ConfigureAwait(false);
                if (waiting is null || waiting.Tenant != endTimer.Tenant || waiting.Revision != endTimer.ExpectedRevision
                    || waiting.Phase != ExecutionPhase.Running || waiting.TimerNamed(endTimer.TimerName) is not { Status: TimerStatus.Set }
                    || (endTimer.Expiry is { } expiring && waiting.ApprovalNamed(expiring.ApprovalId) is not { IsPending: true }))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    "update kernel.timer set status = $1 where execution_id = $2 and name = $3",
                    endTimer.Status.ToString(), endTimer.ExecutionId.Value, endTimer.TimerName).ConfigureAwait(false);
                if (endTimer.TimeoutResult is { } timeout)
                    await ExecuteAsync(connection, tx, ct,
                        """
                        insert into kernel.capability_call (execution_id, ordinal, work_item_name, capability, effect_class, idempotency_key, status, body)
                        values ($1, $2, $3, $4, $5, $6, $7, $8)
                        """,
                        endTimer.ExecutionId.Value, (waiting.CapabilityCalls?.Count ?? 0) + 1, timeout.WorkItemName, timeout.Capability,
                        timeout.EffectClass, timeout.IdempotencyKey, timeout.Status, timeout.Body).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, endTimer, waiting.Phase, waiting.Revision + 1, ct).ConfigureAwait(false);
                if (endTimer.Expiry is { } expiry)
                {
                    await ExecuteAsync(connection, tx, ct,
                        "update kernel.approval set status = $1, reason = $2 where execution_id = $3 and approval_id = $4",
                        ApprovalStatus.Expired.ToString(), expiry.Refusal.Message, endTimer.ExecutionId.Value, expiry.ApprovalId).ConfigureAwait(false);
                    await ExecuteAsync(connection, tx, ct,
                        "update kernel.idempotency set rule = $1, rejection_code = $2, message = $3 where tenant = $4 and key = $5",
                        expiry.Refusal.Rule, expiry.Refusal.RejectionCode, expiry.Refusal.Message,
                        expiry.Refusal.Tenant.Value, expiry.Refusal.Key).ConfigureAwait(false);
                    await AdvanceAsync(connection, tx, endTimer with { Event = expiry.Event }, waiting.Phase, waiting.Revision + 2, ct).ConfigureAwait(false);
                }

                if (endTimer.TimeoutResult is not null)
                    await MarkQuestionResumeAsync(connection, tx, endTimer.ExecutionId, waiting.Revision + 1, ct).ConfigureAwait(false);
                if (endTimer.Ending is { } ending)
                    await AdvanceAsync(connection, tx, endTimer with { Event = ending.Event }, ending.Phase, waiting.Revision + 2, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, endTimer, ct).ConfigureAwait(false);

            case PublishArtifactCommit publish:
                var publishing = await LockExecutionAsync(connection, tx, publish.ExecutionId, ct).ConfigureAwait(false);
                if (publishing is null || publishing.Tenant != publish.Tenant || publishing.Revision != publish.ExpectedRevision
                    || publishing.Phase != ExecutionPhase.Running
                    || publishing.Artifacts.Any(a => a.WorkItemName == publish.Artifact.WorkItemName && a.Version == publish.Artifact.Version))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                await ExecuteAsync(connection, tx, ct,
                    """
                    insert into kernel.artifact (execution_id, ordinal, work_item_name, artifact_type, offering_id, content, version, content_hash, format)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                    """,
                    publish.ExecutionId.Value, publishing.Artifacts.Count + 1, publish.Artifact.WorkItemName,
                    publish.Artifact.ArtifactType, publish.Artifact.OfferingId, publish.Artifact.Content, publish.Artifact.Version,
                    publish.Artifact.ContentHash, publish.Artifact.Format).ConfigureAwait(false);
                await AdvanceAsync(connection, tx, publish, publishing.Phase, publishing.Revision + 1, ct).ConfigureAwait(false);
                return await CommittedAsync(connection, tx, publish, ct).ConfigureAwait(false);

            case RecordRejectionCommit rejection:
                ExecutionState? state = null;
                var target = await LockExecutionAsync(connection, tx, rejection.ExecutionId, ct).ConfigureAwait(false);
                if (rejection.ExpectedRevision is { } revision
                    && (target is null || target.Tenant != rejection.Tenant || target.Revision != revision))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                if (rejection.AppendToExecutionIfPresent && target is not null && target.Tenant == rejection.Tenant)
                {
                    await AdvanceAsync(connection, tx, rejection, target.Phase, target.Revision + 1, ct).ConfigureAwait(false);
                    state = await LoadStateAsync(connection, tx, rejection.ExecutionId, ct).ConfigureAwait(false);
                }
                else
                {
                    var sequence = await NextRejectionSequenceAsync(connection, tx, rejection.Tenant, ct).ConfigureAwait(false);
                    await InsertEventAsync(connection, tx, "kernel.tenant_rejection", rejection.Tenant, rejection.ExecutionId, sequence, rejection.Event, ct).ConfigureAwait(false);
                }

                await InsertIdempotencyAsync(connection, tx, rejection.Idempotency, ct).ConfigureAwait(false);
                return new CommitOutcome(CommitOutcomeKind.Committed, rejection.Idempotency, state);

            default:
                throw new InvalidOperationException($"Unknown commit request {request.GetType().Name}.");
        }
    }

    private static Task MarkQuestionResumeAsync(NpgsqlConnection connection, NpgsqlTransaction tx, ExecutionId execution, long revision, CancellationToken ct) =>
        ExecuteAsync(connection, tx, ct, "update kernel.execution set question_resume_revision = $1 where execution_id = $2", revision, execution.Value);

    /// <summary>Moves the execution to <paramref name="revision"/> and appends the request's event at that sequence.</summary>
    private static async Task AdvanceAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CommitRequest request, ExecutionPhase phase, long revision, CancellationToken ct)
    {
        await ExecuteAsync(connection, tx, ct,
            "update kernel.execution set phase = $1, revision = $2 where execution_id = $3",
            phase.ToString(), revision, request.ExecutionId.Value).ConfigureAwait(false);
        await InsertEventAsync(connection, tx, "kernel.execution_event", request.Tenant, request.ExecutionId, revision, request.Event, ct).ConfigureAwait(false);
    }

    private static async Task<CommitOutcome> CommittedAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CommitRequest request, CancellationToken ct)
    {
        await InsertIdempotencyAsync(connection, tx, request.Idempotency, ct).ConfigureAwait(false);
        var state = await LoadStateAsync(connection, tx, request.ExecutionId, ct).ConfigureAwait(false);
        return new CommitOutcome(CommitOutcomeKind.Committed, request.Idempotency, state);
    }

    private static async Task<ExecutionState?> LockExecutionAsync(NpgsqlConnection connection, NpgsqlTransaction tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("select execution_id from kernel.execution where execution_id = $1 for update", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null or DBNull)
            return null;
        return await LoadStateAsync(connection, tx, id, ct).ConfigureAwait(false);
    }

    private static async Task<long> NextRejectionSequenceAsync(NpgsqlConnection connection, NpgsqlTransaction tx, TenantId tenant, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select coalesce(max(sequence), 0) + 1 from kernel.tenant_rejection where tenant = $1", connection, tx);
        command.Parameters.AddWithValue(tenant.Value);
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static Task InsertEventAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string table, TenantId tenant, ExecutionId executionId, long sequence, PendingEvent pending, CancellationToken ct) =>
        ExecuteAsync(connection, tx, ct,
            $"""
            insert into {table}
                (execution_id, sequence, event_id, type, type_version, subject_kind, subject_id, tenant,
                 occurred_at, actor_id, actor_origin, correlation_id, causation_id, payload_json)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """,
            executionId.Value, sequence, pending.Id.Value, pending.Type, pending.TypeVersion, pending.Subject.Kind, pending.Subject.Id,
            tenant.Value, pending.OccurredAt, pending.Actor.Id.Value, pending.Actor.Origin.ToString(), pending.CorrelationId.Value,
            pending.CausationId, pending.PayloadJson);

    private static Task InsertIdempotencyAsync(NpgsqlConnection connection, NpgsqlTransaction tx, IdempotencyRecord record, CancellationToken ct) =>
        ExecuteAsync(connection, tx, ct,
            """
            insert into kernel.idempotency (tenant, key, accepted, deciding_stage, rule, rejection_code, message, execution_id)
            values ($1, $2, $3, $4, $5, $6, $7, $8)
            """,
            record.Tenant.Value, record.Key, record.Accepted, record.DecidingStage.ToString(), record.Rule, record.RejectionCode, record.Message,
            record.ExecutionId.Value);

    private static async Task<ExecutionState?> LoadStateAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        TenantId tenant;
        string application;
        ExecutionPhase phase;
        long revision;
        string input;
        bool thresholdReached;
        PackageRef? package;
        OutcomeDeclaration? outcome;
        await using (var command = new NpgsqlCommand(
            "select tenant, application_name, phase, revision, input, budget_threshold_reached, package_identity, package_version, outcome_name, outcome_work_item, outcome_contract, outcome_max_repairs from kernel.execution where execution_id = $1",
            connection, tx))
        {
            command.Parameters.AddWithValue(id.Value);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return null;

            tenant = new TenantId(reader.GetString(0));
            application = reader.GetString(1);
            phase = Enum.Parse<ExecutionPhase>(reader.GetString(2));
            revision = reader.GetInt64(3);
            input = reader.GetString(4);
            thresholdReached = reader.GetBoolean(5);
            package = reader.IsDBNull(6) ? null : new PackageRef(reader.GetString(6), reader.IsDBNull(7) ? "" : reader.GetString(7));
            outcome = reader.IsDBNull(8) ? null : new OutcomeDeclaration(reader.GetString(8), reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetInt32(11));
        }

        // One connection runs one command at a time, so the three journals load in turn.
        var artifacts = await LoadArtifactsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var calls = await LoadModelCallsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var steps = await LoadStepsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var profiles = await LoadProfilesAsync(connection, tx, id, ct).ConfigureAwait(false);
        var allocations = await LoadAllocationsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var capabilityCalls = await LoadCapabilityCallsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var spaces = await LoadSpacesAsync(connection, tx, id, ct).ConfigureAwait(false);
        var interactions = await LoadInteractionsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var verdicts = await LoadVerdictsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var splitItems = await LoadSplitItemsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var gateVerdicts = await LoadGateVerdictsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var timers = await LoadTimersAsync(connection, tx, id, ct).ConfigureAwait(false);
        var delegations = await LoadDelegationsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var externalDelegations = await LoadExternalDelegationsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var questions = await LoadQuestionsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var approvals = await LoadApprovalsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var outcomeVerdicts = await LoadOutcomeVerdictsAsync(connection, tx, id, ct).ConfigureAwait(false);
        var repairs = await LoadRepairsAsync(connection, tx, id, ct).ConfigureAwait(false);
        return new ExecutionState(id, tenant, application, phase, revision, artifacts, calls, steps, input, thresholdReached, profiles, allocations, capabilityCalls, spaces, interactions, verdicts, splitItems, gateVerdicts, timers, delegations, package,
            externalDelegations, questions, approvals, outcome, outcomeVerdicts, repairs);
    }

    private static async Task<ApprovalRequest[]> LoadApprovalsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select approval_id, command_json, command_hash, stage, rule, role, status, decider, reason, used, deadline
            from kernel.approval where execution_id = $1 order by requested_revision
            """, connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var approvals = new List<ApprovalRequest>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            approvals.Add(new ApprovalRequest(reader.GetString(0), ParkedCommandJson.Read(reader.GetString(1)),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                Enum.Parse<ApprovalStatus>(reader.GetString(6)), reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetBoolean(9), reader.GetFieldValue<DateTimeOffset>(10)));
        }

        return approvals.ToArray();
    }

    private static async Task<Question[]> LoadQuestionsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select question_id, work_item_name, call_key, asker, question_text, choices, answer_role, answer, answerer
            from kernel.question where execution_id = $1 order by asked_revision
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var questions = new List<Question>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            questions.Add(new Question(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<string[]>(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return questions.ToArray();
    }

    private static async Task<DelegationLink[]> LoadDelegationsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, delegator, delegatee, depth, status, handoff from kernel.delegation where execution_id = $1 order by ordinal",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var links = new List<DelegationLink>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            links.Add(new DelegationLink(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                Enum.Parse<DelegationStatus>(reader.GetString(4)),
                JsonSerializer.Deserialize<ArtifactReference[]>(reader.GetString(5))!));
        }

        return links.ToArray();
    }

    private static async Task<ExternalDelegation[]> LoadExternalDelegationsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, delegator, agent, skill, card_hash, reserved_usd, status, task_id, task_state, reason from kernel.external_delegation where execution_id = $1 order by ordinal",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<ExternalDelegation>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new ExternalDelegation(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDecimal(5),
                Enum.Parse<ExternalDelegationStatus>(reader.GetString(6)),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return items.ToArray();
    }

    private static async Task<DurableTimer[]> LoadTimersAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select name, purpose, due_at, status from kernel.timer where execution_id = $1 order by ordinal", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<DurableTimer>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            items.Add(new DurableTimer(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), Enum.Parse<TimerStatus>(reader.GetString(3))));
        return items.ToArray();
    }

    private static async Task<PublishedArtifact[]> LoadArtifactsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select work_item_name, artifact_type, offering_id, content, version, content_hash, format
            from kernel.artifact where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<PublishedArtifact>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            items.Add(new PublishedArtifact(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        return items.ToArray();
    }

    private static async Task<AgentProfileSelection[]> LoadProfilesAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select agent, profile from kernel.agent_profile where execution_id = $1 order by agent", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<AgentProfileSelection>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            items.Add(new AgentProfileSelection(reader.GetString(0), reader.GetString(1)));
        return items.ToArray();
    }

    private static async Task<WorkAllocation[]> LoadAllocationsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, profile, offering_id from kernel.allocation where execution_id = $1 order by work_item_name", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<WorkAllocation>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new WorkAllocation(
                reader.GetString(0), await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? null : reader.GetString(1), reader.GetString(2)));
        }
        return items.ToArray();
    }

    private static async Task<StepJournal[]> LoadStepsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select work_item_name, step_number, outcome, inputs, agent
            from kernel.step where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<StepJournal>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new StepJournal(
                reader.GetString(0), reader.GetInt32(1),
                await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetString(2),
                await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : JsonSerializer.Deserialize<ArtifactReference[]>(reader.GetString(3)),
                await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : reader.GetString(4)));
        }
        return items.ToArray();
    }

    private static async Task<CapabilityCallJournal[]> LoadCapabilityCallsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select work_item_name, capability, effect_class, idempotency_key, status, body, arguments_json, sending
            from kernel.capability_call where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<CapabilityCallJournal>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new CapabilityCallJournal(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : reader.GetInt32(4),
                await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? null : reader.GetString(5),
                await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetString(6),
                await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : reader.GetBoolean(7)));
        }

        return items.ToArray();
    }

    private static async Task<SpaceDefinition[]> LoadSpacesAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select name, pattern, members from kernel.space where execution_id = $1 order by name", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<SpaceDefinition>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new SpaceDefinition(reader.GetString(0), reader.GetString(1), JsonSerializer.Deserialize<string[]>(reader.GetString(2))!));
        }

        return items.ToArray();
    }

    private static async Task<Interaction[]> LoadInteractionsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select space_name, sequence, sender, recipient, kind, content, artifact_work_item, artifact_version, artifact_hash
            from kernel.interaction where execution_id = $1 order by space_name, sequence
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<Interaction>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new Interaction(
                reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : new ArtifactReference(reader.GetString(6), reader.GetInt32(7), reader.GetString(8))));
        }

        return items.ToArray();
    }

    private static async Task<SplitWorkItem[]> LoadSplitItemsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, parent, depth, agent, instruction, after_items from kernel.split_item where execution_id = $1 order by ordinal",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<SplitWorkItem>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new SplitWorkItem(
                reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                JsonSerializer.Deserialize<string[]>(reader.GetString(5))!));
        }

        return items.ToArray();
    }

    private static async Task<GateVerdict[]> LoadGateVerdictsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, draft, contract, outcome, not_passed from kernel.gate_verdict where execution_id = $1 order by work_item_name, draft",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<GateVerdict>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new GateVerdict(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                JsonSerializer.Deserialize<string[]>(reader.GetString(4))!));
        }

        return items.ToArray();
    }

    private static async Task<OutcomeVerdict[]> LoadOutcomeVerdictsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, version, content_hash, contract, outcome, not_passed, results from kernel.outcome_verdict where execution_id = $1 order by ordinal",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<OutcomeVerdict>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new OutcomeVerdict(
                new ArtifactReference(reader.GetString(0), reader.GetInt32(1), reader.GetString(2)), reader.GetString(3), reader.GetString(4),
                JsonSerializer.Deserialize<string[]>(reader.GetString(5))!, JsonSerializer.Deserialize<OutcomeCriterionResult[]>(reader.GetString(6))!));
        }

        return items.ToArray();
    }

    private static async Task<RepairWorkItem[]> LoadRepairsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, target, kind, round, agent, answers_version, answers_hash, criteria from kernel.repair_item where execution_id = $1 order by round",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<RepairWorkItem>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var target = reader.GetString(1);
            items.Add(new RepairWorkItem(
                reader.GetString(0), target, reader.GetString(2), reader.GetInt32(3), reader.GetString(4),
                new ArtifactReference(target, reader.GetInt32(5), reader.GetString(6)), JsonSerializer.Deserialize<string[]>(reader.GetString(7))!));
        }

        return items.ToArray();
    }

    private static async Task<QualityVerdict[]> LoadVerdictsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select work_item_name, draft, criterion, outcome, mandatory, score, confidence, rationale, evidence from kernel.verdict where execution_id = $1 order by work_item_name, draft, criterion",
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<QualityVerdict>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new QualityVerdict(
                reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
                await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? null : reader.GetDecimal(5),
                await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetDecimal(6),
                await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : reader.GetString(7),
                JsonSerializer.Deserialize<string[]>(reader.GetString(8))!));
        }

        return items.ToArray();
    }

    private static string? ToolRequestsJson(IReadOnlyList<ModelToolRequest>? requests) =>
        requests is { Count: > 0 } ? JsonSerializer.Serialize(requests) : null;

    private static IReadOnlyList<ModelToolRequest>? ToolRequestsOf(string json) => JsonSerializer.Deserialize<ModelToolRequest[]>(json);

    private static async Task<ModelCallJournal[]> LoadModelCallsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select work_item_name, offering_id, idempotency_key, content, failed_attempts, last_failure, reserved_usd, actual_usd, turn, tool_requests, inputs, reads, reserved_tokens, actual_tokens, requested_by
            from kernel.model_call where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var items = new List<ModelCallJournal>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new ModelCallJournal(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetString(3),
                reader.GetInt32(4),
                await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? null : reader.GetString(5),
                await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetDecimal(6),
                await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : reader.GetDecimal(7),
                reader.GetInt32(8),
                await reader.IsDBNullAsync(9, ct).ConfigureAwait(false) ? null : ToolRequestsOf(reader.GetString(9)),
                await reader.IsDBNullAsync(10, ct).ConfigureAwait(false) ? null : JsonSerializer.Deserialize<ArtifactReference[]>(reader.GetString(10)),
                await reader.IsDBNullAsync(11, ct).ConfigureAwait(false) ? null : JsonSerializer.Deserialize<InteractionReference[]>(reader.GetString(11)),
                await reader.IsDBNullAsync(12, ct).ConfigureAwait(false) ? null : reader.GetInt64(12),
                await reader.IsDBNullAsync(13, ct).ConfigureAwait(false) ? null : reader.GetInt64(13),
                await reader.IsDBNullAsync(14, ct).ConfigureAwait(false) ? null : new PrincipalId(reader.GetString(14))));
        }
        return items.ToArray();
    }

    private static async Task<IdempotencyRecord?> LoadIdempotencyAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, TenantId tenant, string key, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            select accepted, deciding_stage, rule, rejection_code, message, execution_id
            from kernel.idempotency where tenant = $1 and key = $2
            """,
            connection, tx);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(key);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;

        return new IdempotencyRecord(
            tenant,
            key,
            reader.GetBoolean(0),
            Enum.Parse<AdmissionStage>(reader.GetString(1)),
            reader.GetString(2),
            await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetString(3),
            reader.GetString(4),
            new ExecutionId(await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? "" : reader.GetString(5)));
    }

    private static async Task<IReadOnlyList<EventEnvelope>> ReadEventsAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var events = new List<EventEnvelope>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            events.Add(new EventEnvelope(
                new EventId(reader.GetString(0)),
                reader.GetString(1),
                reader.GetInt32(2),
                new SubjectRef(reader.GetString(3), reader.GetString(4)),
                new TenantId(reader.GetString(5)),
                new ExecutionId(reader.GetString(6)),
                reader.GetInt64(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                new Principal(new PrincipalId(reader.GetString(9)), Enum.Parse<CommandOrigin>(reader.GetString(10))),
                new CorrelationId(reader.GetString(11)),
                reader.GetString(12),
                reader.GetString(13)));
        }
        return events;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct, string sql, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values)
            command.Parameters.AddWithValue(value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string ReadMigration(string name)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream is null)
            throw new InvalidOperationException($"The migration {name} is not embedded in AgentOS.Persistence.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
