using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using Npgsql;

namespace AgentOS.Persistence;

/// <summary>
/// PostgreSQL implementation of <see cref="IAccessStore"/> (ADR-0046), in the same database as the execution store. A save
/// is one transaction, so a registry change is kept whole or not at all.
/// </summary>
public sealed class PostgresAccessStore : IAccessStore, IDisposable, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public bool SupportsSharedRefresh => true;

    private PostgresAccessStore(string connectionString) => _dataSource = NpgsqlDataSource.Create(connectionString);

    /// <summary>Opens the store, first bringing the kernel schema up to date.</summary>
    public static async Task<PostgresAccessStore> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A PostgreSQL connection string is required.", nameof(connectionString));
        }

        await PostgresExecutionStore.EnsureCurrentSchemaAsync(connectionString, cancellationToken).ConfigureAwait(false);
        return new PostgresAccessStore(connectionString);
    }

    public async Task<AccessRecords> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tenants = await ReadAsync(connection, "select tenant_id, issuers from kernel.access_tenant order by tenant_id", row =>
            new AccessTenant(new TenantId(row.GetString(0)), List(row.GetString(1))), cancellationToken).ConfigureAwait(false);
        var principals = await ReadAsync(connection, "select tenant_id, principal_id, kind from kernel.access_principal order by tenant_id, principal_id", row =>
            new AccessPrincipal(new TenantId(row.GetString(0)), new PrincipalId(row.GetString(1)), Enum.Parse<PrincipalKind>(row.GetString(2))), cancellationToken).ConfigureAwait(false);
        var grants = await ReadAsync(
            connection,
            "select tenant_id, principal_id, action, resource, expires, grantor from kernel.access_grant order by tenant_id, principal_id, action, resource",
            row => new Grant(
                new TenantId(row.GetString(0)),
                new PrincipalId(row.GetString(1)),
                row.GetString(2),
                row.GetString(3),
                row.IsDBNull(4) ? null : row.GetFieldValue<DateTimeOffset>(4),
                row.IsDBNull(5) ? null : new PrincipalId(row.GetString(5))),
            cancellationToken).ConfigureAwait(false);
        var roles = await ReadAsync(connection, "select tenant_id, application, role, principals, groups from kernel.access_role order by tenant_id, application, role", row =>
            new RoleBinding(
                new TenantId(row.GetString(0)),
                row.GetString(1),
                row.GetString(2),
                List(row.GetString(3)).Select(id => new PrincipalId(id)).ToList(),
                List(row.GetString(4))), cancellationToken).ConfigureAwait(false);
        return new AccessRecords(tenants, principals, grants, roles);
    }

    public async Task SaveAsync(AccessRecords changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var tenant in changes.Tenants)
        {
            await ExecuteAsync(
                connection,
                "insert into kernel.access_tenant (tenant_id, issuers) values ($1, $2) on conflict (tenant_id) do update set issuers = excluded.issuers",
                cancellationToken,
                tenant.Id.Value,
                JsonSerializer.Serialize(tenant.Issuers)).ConfigureAwait(false);
        }

        foreach (var principal in changes.Principals)
        {
            await ExecuteAsync(
                connection,
                "insert into kernel.access_principal (tenant_id, principal_id, kind) values ($1, $2, $3) on conflict (tenant_id, principal_id) do update set kind = excluded.kind",
                cancellationToken,
                principal.Tenant.Value,
                principal.Id.Value,
                principal.Kind.ToString()).ConfigureAwait(false);
        }

        foreach (var grant in changes.Grants)
        {
            await ExecuteAsync(
                connection,
                "insert into kernel.access_grant (tenant_id, principal_id, action, resource, expires, grantor) values ($1, $2, $3, $4, $5, $6) "
                + "on conflict (tenant_id, principal_id, action, resource) do update set expires = excluded.expires, grantor = excluded.grantor",
                cancellationToken,
                grant.Tenant.Value,
                grant.Principal.Value,
                grant.Action,
                grant.Resource,
                grant.Expires is { } expires ? expires.ToUniversalTime() : DBNull.Value,
                grant.Grantor is { } grantor ? grantor.Value : DBNull.Value).ConfigureAwait(false);
        }

        foreach (var role in changes.Roles)
        {
            await ExecuteAsync(
                connection,
                "insert into kernel.access_role (tenant_id, application, role, principals, groups) values ($1, $2, $3, $4, $5) "
                + "on conflict (tenant_id, application, role) do update set principals = excluded.principals, groups = excluded.groups",
                cancellationToken,
                role.Tenant.Value,
                role.Application,
                role.Role,
                JsonSerializer.Serialize(role.Principals.Select(id => id.Value)),
                JsonSerializer.Serialize(role.Groups)).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RevokeGrantAsync(
        TenantId tenant, PrincipalId principal, string action, string resource, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            "delete from kernel.access_grant where tenant_id = $1 and principal_id = $2 and action = $3 and resource = $4",
            cancellationToken,
            tenant.Value,
            principal.Value,
            action,
            resource).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccessChangeRecord> RecordChangeAsync(
        TenantId tenant, PrincipalId actor, DateTimeOffset occurredAt, string kind, string target, string summary, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "insert into kernel.access_change (tenant_id, actor_id, occurred_at, kind, target, summary) "
            + "values ($1, $2, $3, $4, $5, $6) returning sequence",
            connection);
        command.Parameters.Add(new NpgsqlParameter { Value = tenant.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = actor.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = occurredAt.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter { Value = kind });
        command.Parameters.Add(new NpgsqlParameter { Value = target });
        command.Parameters.Add(new NpgsqlParameter { Value = summary });
        var sequence = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return new AccessChangeRecord(sequence, tenant, actor, occurredAt.ToUniversalTime(), kind, target, summary);
    }

    public async Task<IReadOnlyList<AccessChangeRecord>> LoadChangesAsync(TenantId tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "select sequence, tenant_id, actor_id, occurred_at, kind, target, summary "
            + "from kernel.access_change where tenant_id = $1 order by sequence",
            connection);
        command.Parameters.Add(new NpgsqlParameter { Value = tenant.Value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<AccessChangeRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new AccessChangeRecord(
                reader.GetInt64(0),
                new TenantId(reader.GetString(1)),
                new PrincipalId(reader.GetString(2)),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6)));
        }

        return rows;
    }

    public void Dispose() => _dataSource.Dispose();

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private static List<string> List(string json) => JsonSerializer.Deserialize<List<string>>(json) ?? [];

    private static async Task<List<T>> ReadAsync<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
