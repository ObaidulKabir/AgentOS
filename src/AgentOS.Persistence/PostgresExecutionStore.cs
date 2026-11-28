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
/// </summary>
public sealed class PostgresExecutionStore : IExecutionStore, IDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresExecutionStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A PostgreSQL connection string is required.", nameof(connectionString));
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>
    /// Opens a store, applying <c>db/migrations/0002_execution_log.sql</c> when the lease table
    /// is not there yet. Later migrations belong to the migration runner; this only bootstraps
    /// the current log.
    /// </summary>
    public static PostgresExecutionStore Open(string connectionString)
    {
        EnsureCurrentSchema(connectionString);
        return new PostgresExecutionStore(connectionString);
    }

    public static void EnsureCurrentSchema(string connectionString)
    {
        using var dataSource = NpgsqlDataSource.Create(connectionString);
        using var connection = dataSource.OpenConnection();
        using var probe = new NpgsqlCommand("select to_regclass('kernel.lease')::text", connection);
        if (probe.ExecuteScalar() is not string)
        {
            using var apply = new NpgsqlCommand(SchemaSql(), connection);
            apply.ExecuteNonQuery();
            return;
        }

        using var stepProbe = new NpgsqlCommand("select to_regclass('kernel.step')::text", connection);
        if (stepProbe.ExecuteScalar() is string)
            return;

        using var steps = new NpgsqlCommand(StepSql(), connection);
        steps.ExecuteNonQuery();
    }

    internal static void RecreateSchema(string connectionString)
    {
        using var dataSource = NpgsqlDataSource.Create(connectionString);
        using var connection = dataSource.OpenConnection();
        using (var drop = new NpgsqlCommand("drop schema if exists kernel cascade", connection))
            drop.ExecuteNonQuery();
        using var apply = new NpgsqlCommand(SchemaSql(), connection);
        apply.ExecuteNonQuery();
    }

    public long Epoch
    {
        get
        {
            using var connection = _dataSource.OpenConnection();
            using var command = new NpgsqlCommand("select epoch from kernel.lease where id = 1", connection);
            return (long)command.ExecuteScalar()!;
        }
    }

    /// <summary>Lease handoff. Commits that already read the previous epoch fail closed.</summary>
    public void AdvanceEpoch()
    {
        using var connection = _dataSource.OpenConnection();
        using var command = new NpgsqlCommand("update kernel.lease set epoch = epoch + 1 where id = 1", connection);
        command.ExecuteNonQuery();
    }

    public ExecutionState? FindExecution(ExecutionId id)
    {
        using var connection = _dataSource.OpenConnection();
        return LoadState(connection, null, id);
    }

    public IdempotencyRecord? FindIdempotency(TenantId tenant, string idempotencyKey)
    {
        using var connection = _dataSource.OpenConnection();
        return LoadIdempotency(connection, null, tenant, idempotencyKey);
    }

    public IReadOnlyList<EventEnvelope> ExecutionEvents(ExecutionId id)
    {
        using var connection = _dataSource.OpenConnection();
        using var command = new NpgsqlCommand(
            """
            select event_id, type, type_version, subject_kind, subject_id, tenant, execution_id,
                   sequence, occurred_at, actor_id, actor_origin, correlation_id, causation_id, payload_json
            from kernel.execution_event
            where execution_id = $1
            order by sequence
            """,
            connection);
        command.Parameters.AddWithValue(id.Value);
        return ReadEvents(command);
    }

    public IReadOnlyList<EventEnvelope> TenantRejections(TenantId tenant)
    {
        using var connection = _dataSource.OpenConnection();
        using var command = new NpgsqlCommand(
            """
            select event_id, type, type_version, subject_kind, subject_id, tenant, execution_id,
                   sequence, occurred_at, actor_id, actor_origin, correlation_id, causation_id, payload_json
            from kernel.tenant_rejection
            where tenant = $1
            order by sequence
            """,
            connection);
        command.Parameters.AddWithValue(tenant.Value);
        return ReadEvents(command);
    }

    public CommitOutcome Commit(long expectedEpoch, CommitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var connection = _dataSource.OpenConnection();
        using var tx = connection.BeginTransaction();

        using (var lease = new NpgsqlCommand("select epoch from kernel.lease where id = 1 for update", connection, tx))
        {
            var epoch = (long)lease.ExecuteScalar()!;
            if (epoch != expectedEpoch)
            {
                tx.Rollback();
                return new CommitOutcome(CommitOutcomeKind.StaleEpoch, null, null);
            }
        }

        var existing = LoadIdempotency(connection, tx, request.Idempotency.Tenant, request.Idempotency.Key);
        if (existing is not null)
        {
            var current = LoadState(connection, tx, request.ExecutionId);
            tx.Commit();
            return new CommitOutcome(CommitOutcomeKind.Duplicate, existing, current);
        }

        var outcome = Apply(connection, tx, request);
        if (outcome.Kind != CommitOutcomeKind.Committed)
        {
            tx.Rollback();
            return outcome;
        }

        tx.Commit();
        return outcome;
    }

    public void Dispose() => _dataSource.Dispose();

    private static CommitOutcome Apply(NpgsqlConnection connection, NpgsqlTransaction tx, CommitRequest request)
    {
        switch (request)
        {
            case CreateExecutionCommit create:
                if (LoadState(connection, tx, create.ExecutionId) is not null)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                Execute(connection, tx,
                    """
                    insert into kernel.execution (execution_id, tenant, application_name, phase, revision)
                    values ($1, $2, $3, $4, 1)
                    """,
                    create.ExecutionId.Value, create.Tenant.Value, create.ApplicationName, nameof(ExecutionPhase.Running));
                InsertEvent(connection, tx, "kernel.execution_event", create.Tenant, create.ExecutionId, 1, create.Event);
                InsertIdempotency(connection, tx, create.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, create.Idempotency, LoadState(connection, tx, create.ExecutionId));

            case ApplyTransitionCommit apply:
                var running = LockExecution(connection, tx, apply.ExecutionId);
                if (running is null || running.Tenant != apply.Tenant || running.Revision != apply.ExpectedRevision || running.Phase != ExecutionPhase.Running)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var nextRevision = running.Revision + 1;
                SetRevision(connection, tx, apply.ExecutionId, apply.Phase, nextRevision);
                InsertEvent(connection, tx, "kernel.execution_event", apply.Tenant, apply.ExecutionId, nextRevision, apply.Event);
                InsertIdempotency(connection, tx, apply.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, apply.Idempotency, LoadState(connection, tx, apply.ExecutionId));

            case BeginModelCallCommit begin:
                var beginning = LockExecution(connection, tx, begin.ExecutionId);
                if (beginning is null || beginning.Tenant != begin.Tenant || beginning.Revision != begin.ExpectedRevision
                    || beginning.Phase != ExecutionPhase.Running
                    || beginning.ModelCalls.Any(c => c.WorkItemName == begin.Call.WorkItemName))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var beginRevision = beginning.Revision + 1;
                Execute(connection, tx,
                    """
                    insert into kernel.model_call (execution_id, ordinal, work_item_name, offering_id, idempotency_key, content)
                    values ($1, $2, $3, $4, $5, $6)
                    """,
                    begin.ExecutionId.Value, beginning.ModelCalls.Count + 1, begin.Call.WorkItemName, begin.Call.OfferingId, begin.Call.IdempotencyKey, begin.Call.Content);
                SetRevision(connection, tx, begin.ExecutionId, beginning.Phase, beginRevision);
                InsertEvent(connection, tx, "kernel.execution_event", begin.Tenant, begin.ExecutionId, beginRevision, begin.Event);
                InsertIdempotency(connection, tx, begin.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, begin.Idempotency, LoadState(connection, tx, begin.ExecutionId));

            case CompleteModelCallCommit complete:
                var completing = LockExecution(connection, tx, complete.ExecutionId);
                var open = completing?.ModelCalls.FirstOrDefault(c => c.WorkItemName == complete.WorkItemName);
                if (completing is null || completing.Tenant != complete.Tenant || completing.Revision != complete.ExpectedRevision
                    || completing.Phase != ExecutionPhase.Running || open is null || open.Content is not null || open.OfferingId != complete.OfferingId)
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var completeRevision = completing.Revision + 1;
                Execute(connection, tx,
                    "update kernel.model_call set content = $1 where execution_id = $2 and work_item_name = $3",
                    complete.Content, complete.ExecutionId.Value, complete.WorkItemName);
                SetRevision(connection, tx, complete.ExecutionId, completing.Phase, completeRevision);
                InsertEvent(connection, tx, "kernel.execution_event", complete.Tenant, complete.ExecutionId, completeRevision, complete.Event);
                InsertIdempotency(connection, tx, complete.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, complete.Idempotency, LoadState(connection, tx, complete.ExecutionId));

            case BeginStepCommit beginStep:
                var stepping = LockExecution(connection, tx, beginStep.ExecutionId);
                if (stepping is null || stepping.Tenant != beginStep.Tenant || stepping.Revision != beginStep.ExpectedRevision
                    || stepping.Phase != ExecutionPhase.Running
                    || stepping.Steps.Any(s => s.WorkItemName == beginStep.Step.WorkItemName))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var stepRevision = stepping.Revision + 1;
                Execute(connection, tx,
                    """
                    insert into kernel.step (execution_id, ordinal, work_item_name, step_number, outcome)
                    values ($1, $2, $3, $4, $5)
                    """,
                    beginStep.ExecutionId.Value, stepping.Steps.Count + 1, beginStep.Step.WorkItemName, beginStep.Step.Number, beginStep.Step.Outcome);
                SetRevision(connection, tx, beginStep.ExecutionId, stepping.Phase, stepRevision);
                InsertEvent(connection, tx, "kernel.execution_event", beginStep.Tenant, beginStep.ExecutionId, stepRevision, beginStep.Event);
                InsertIdempotency(connection, tx, beginStep.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, beginStep.Idempotency, LoadState(connection, tx, beginStep.ExecutionId));

            case CompleteStepCommit completeStep:
                var closing = LockExecution(connection, tx, completeStep.ExecutionId);
                var openStep = closing?.Steps.FirstOrDefault(s => s.WorkItemName == completeStep.WorkItemName);
                if (closing is null || closing.Tenant != completeStep.Tenant || closing.Revision != completeStep.ExpectedRevision
                    || closing.Phase != ExecutionPhase.Running || openStep is null || openStep.Outcome is not null
                    || closing.Artifacts.All(a => a.WorkItemName != completeStep.WorkItemName))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var closeRevision = closing.Revision + 1;
                Execute(connection, tx,
                    "update kernel.step set outcome = $1 where execution_id = $2 and work_item_name = $3",
                    completeStep.Outcome, completeStep.ExecutionId.Value, completeStep.WorkItemName);
                SetRevision(connection, tx, completeStep.ExecutionId, closing.Phase, closeRevision);
                InsertEvent(connection, tx, "kernel.execution_event", completeStep.Tenant, completeStep.ExecutionId, closeRevision, completeStep.Event);
                InsertIdempotency(connection, tx, completeStep.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, completeStep.Idempotency, LoadState(connection, tx, completeStep.ExecutionId));

            case PublishArtifactCommit publish:
                var publishing = LockExecution(connection, tx, publish.ExecutionId);
                if (publishing is null || publishing.Tenant != publish.Tenant || publishing.Revision != publish.ExpectedRevision
                    || publishing.Phase != ExecutionPhase.Running
                    || publishing.Artifacts.Any(a => a.WorkItemName == publish.Artifact.WorkItemName))
                    return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);

                var publishRevision = publishing.Revision + 1;
                Execute(connection, tx,
                    """
                    insert into kernel.artifact (execution_id, ordinal, work_item_name, artifact_type, offering_id, content)
                    values ($1, $2, $3, $4, $5, $6)
                    """,
                    publish.ExecutionId.Value, publishing.Artifacts.Count + 1, publish.Artifact.WorkItemName,
                    publish.Artifact.ArtifactType, publish.Artifact.OfferingId, publish.Artifact.Content);
                SetRevision(connection, tx, publish.ExecutionId, publishing.Phase, publishRevision);
                InsertEvent(connection, tx, "kernel.execution_event", publish.Tenant, publish.ExecutionId, publishRevision, publish.Event);
                InsertIdempotency(connection, tx, publish.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, publish.Idempotency, LoadState(connection, tx, publish.ExecutionId));

            case RecordRejectionCommit rejection:
                ExecutionState? state = null;
                var target = LockExecution(connection, tx, rejection.ExecutionId);
                if (rejection.AppendToExecutionIfPresent && target is not null && target.Tenant == rejection.Tenant)
                {
                    var revision = target.Revision + 1;
                    SetRevision(connection, tx, rejection.ExecutionId, target.Phase, revision);
                    InsertEvent(connection, tx, "kernel.execution_event", rejection.Tenant, rejection.ExecutionId, revision, rejection.Event);
                    state = LoadState(connection, tx, rejection.ExecutionId);
                }
                else
                {
                    var sequence = NextRejectionSequence(connection, tx, rejection.Tenant);
                    InsertEvent(connection, tx, "kernel.tenant_rejection", rejection.Tenant, rejection.ExecutionId, sequence, rejection.Event);
                }

                InsertIdempotency(connection, tx, rejection.Idempotency);
                return new CommitOutcome(CommitOutcomeKind.Committed, rejection.Idempotency, state);

            default:
                throw new InvalidOperationException($"Unknown commit request {request.GetType().Name}.");
        }
    }

    private static ExecutionState? LockExecution(NpgsqlConnection connection, NpgsqlTransaction tx, ExecutionId id)
    {
        using var command = new NpgsqlCommand("select execution_id from kernel.execution where execution_id = $1 for update", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        if (command.ExecuteScalar() is null or DBNull)
            return null;
        return LoadState(connection, tx, id);
    }

    private static void SetRevision(NpgsqlConnection connection, NpgsqlTransaction tx, ExecutionId id, ExecutionPhase phase, long revision)
    {
        Execute(connection, tx,
            "update kernel.execution set phase = $1, revision = $2 where execution_id = $3",
            phase.ToString(), revision, id.Value);
    }

    private static long NextRejectionSequence(NpgsqlConnection connection, NpgsqlTransaction tx, TenantId tenant)
    {
        using var command = new NpgsqlCommand(
            "select coalesce(max(sequence), 0) + 1 from kernel.tenant_rejection where tenant = $1", connection, tx);
        command.Parameters.AddWithValue(tenant.Value);
        return (long)command.ExecuteScalar()!;
    }

    private static void InsertEvent(NpgsqlConnection connection, NpgsqlTransaction tx, string table, TenantId tenant, ExecutionId executionId, long sequence, PendingEvent pending)
    {
        Execute(connection, tx,
            $"""
            insert into {table}
                (execution_id, sequence, event_id, type, type_version, subject_kind, subject_id, tenant,
                 occurred_at, actor_id, actor_origin, correlation_id, causation_id, payload_json)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """,
            executionId.Value, sequence, pending.Id.Value, pending.Type, pending.TypeVersion, pending.Subject.Kind, pending.Subject.Id,
            tenant.Value, pending.OccurredAt, pending.Actor.Id.Value, pending.Actor.Origin.ToString(), pending.CorrelationId.Value,
            pending.CausationId, pending.PayloadJson);
    }

    private static void InsertIdempotency(NpgsqlConnection connection, NpgsqlTransaction tx, IdempotencyRecord record)
    {
        Execute(connection, tx,
            """
            insert into kernel.idempotency (tenant, key, accepted, deciding_stage, rule, rejection_code, message)
            values ($1, $2, $3, $4, $5, $6, $7)
            """,
            record.Tenant.Value, record.Key, record.Accepted, record.DecidingStage.ToString(), record.Rule, record.RejectionCode, record.Message);
    }

    private static ExecutionState? LoadState(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id)
    {
        using var command = new NpgsqlCommand(
            "select tenant, application_name, phase, revision from kernel.execution where execution_id = $1", connection, tx);
        command.Parameters.AddWithValue(id.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var tenant = new TenantId(reader.GetString(0));
        var application = reader.GetString(1);
        var phase = Enum.Parse<ExecutionPhase>(reader.GetString(2));
        var revision = reader.GetInt64(3);
        reader.Close();

        return new ExecutionState(
            id, tenant, application, phase, revision,
            LoadArtifacts(connection, tx, id), LoadModelCalls(connection, tx, id), LoadSteps(connection, tx, id));
    }

    private static PublishedArtifact[] LoadArtifacts(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id)
    {
        using var command = new NpgsqlCommand(
            """
            select work_item_name, artifact_type, offering_id, content
            from kernel.artifact where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        using var reader = command.ExecuteReader();
        var items = new List<PublishedArtifact>();
        while (reader.Read())
            items.Add(new PublishedArtifact(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return items.ToArray();
    }

    private static StepJournal[] LoadSteps(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id)
    {
        using var command = new NpgsqlCommand(
            """
            select work_item_name, step_number, outcome
            from kernel.step where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        using var reader = command.ExecuteReader();
        var items = new List<StepJournal>();
        while (reader.Read())
        {
            items.Add(new StepJournal(
                reader.GetString(0), reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        return items.ToArray();
    }

    private static ModelCallJournal[] LoadModelCalls(NpgsqlConnection connection, NpgsqlTransaction? tx, ExecutionId id)
    {
        using var command = new NpgsqlCommand(
            """
            select work_item_name, offering_id, idempotency_key, content
            from kernel.model_call where execution_id = $1 order by ordinal
            """,
            connection, tx);
        command.Parameters.AddWithValue(id.Value);
        using var reader = command.ExecuteReader();
        var items = new List<ModelCallJournal>();
        while (reader.Read())
        {
            items.Add(new ModelCallJournal(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return items.ToArray();
    }

    private static IdempotencyRecord? LoadIdempotency(NpgsqlConnection connection, NpgsqlTransaction? tx, TenantId tenant, string key)
    {
        using var command = new NpgsqlCommand(
            """
            select accepted, deciding_stage, rule, rejection_code, message
            from kernel.idempotency where tenant = $1 and key = $2
            """,
            connection, tx);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(key);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return new IdempotencyRecord(
            tenant,
            key,
            reader.GetBoolean(0),
            Enum.Parse<AdmissionStage>(reader.GetString(1)),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4));
    }

    private static List<EventEnvelope> ReadEvents(NpgsqlCommand command)
    {
        using var reader = command.ExecuteReader();
        var events = new List<EventEnvelope>();
        while (reader.Read())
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

    private static void Execute(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, params object?[] values)
    {
        using var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values)
            command.Parameters.AddWithValue(value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static string SchemaSql() => ReadMigration("AgentOS.Persistence.0002_execution_log.sql");

    private static string StepSql() => ReadMigration("AgentOS.Persistence.0003_step_journal.sql");

    private static string ReadMigration(string name)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream is null)
            throw new InvalidOperationException($"The migration {name} is not embedded in AgentOS.Persistence.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
