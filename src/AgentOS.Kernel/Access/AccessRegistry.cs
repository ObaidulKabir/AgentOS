using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;

namespace AgentOS.Kernel.Access;

/// <summary>Whether a registered principal is a person or a service; the registry says so, never the token (ADR-0046).</summary>
public enum PrincipalKind
{
    Human,
    Service,
}

/// <summary>A tenant, and the issuers whose tokens may name it, by their aliases.</summary>
public sealed record AccessTenant(TenantId Id, IReadOnlyList<string> Issuers);

/// <summary>A principal registered in a tenant. An authenticated caller who is not registered holds nothing.</summary>
public sealed record AccessPrincipal(TenantId Tenant, PrincipalId Id, PrincipalKind Kind);

/// <summary>
/// Who an application's <c>requires role</c> reaches in a tenant: registered principals, or values of an issuer's group
/// claim. Approvals, waivers and notifications read the bindings once they exist (ADR-0046).
/// </summary>
public sealed record RoleBinding(TenantId Tenant, string Application, string Role, IReadOnlyList<PrincipalId> Principals, IReadOnlyList<string> Groups);

/// <summary>Registry records: everything stored, or a set of changes to apply.</summary>
public sealed record AccessRecords(
    IReadOnlyList<AccessTenant> Tenants, IReadOnlyList<AccessPrincipal> Principals, IReadOnlyList<Grant> Grants, IReadOnlyList<RoleBinding> Roles)
{
    public static AccessRecords Empty { get; } = new([], [], [], []);

    /// <summary>
    /// These records with <paramref name="changes"/> applied: a tenant replaced by id, a principal by tenant and id, a grant by
    /// tenant, principal, action and resource, and a role binding by tenant, application and role. Applying the same changes
    /// twice gives the same records.
    /// </summary>
    public AccessRecords With(AccessRecords changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return new AccessRecords(
            Upsert(Tenants, changes.Tenants, tenant => tenant.Id),
            Upsert(Principals, changes.Principals, principal => (principal.Tenant, principal.Id)),
            Upsert(Grants, changes.Grants, grant => (grant.Tenant, grant.Principal, grant.Action, grant.Resource)),
            Upsert(Roles, changes.Roles, role => (role.Tenant, role.Application, role.Role)));
    }

    /// <summary>
    /// These records with a specific grant removed by tenant, principal, action, and resource.
    /// Removing a grant that is not present returns the same records unchanged.
    /// </summary>
    public AccessRecords WithoutGrant(TenantId tenant, PrincipalId principal, string action, string resource) =>
        new(
            Tenants,
            Principals,
            Grants.Where(grant => !(grant.Tenant == tenant && grant.Principal == principal && grant.Action == action && grant.Resource == resource)).ToList(),
            Roles);

    private static List<T> Upsert<T, TKey>(IReadOnlyList<T> current, IReadOnlyList<T> changes, Func<T, TKey> key)
        where TKey : notnull
    {
        var merged = current.ToList();
        foreach (var change in changes)
        {
            var at = merged.FindIndex(item => EqualityComparer<TKey>.Default.Equals(key(item), key(change)));
            if (at >= 0)
            {
                merged[at] = change;
            }
            else
            {
                merged.Add(change);
            }
        }

        return merged;
    }
}

/// <summary>An immutable audit entry for one change to the access registry (ADR-0046).</summary>
public sealed record AccessChangeRecord(
    long Sequence,
    TenantId Tenant,
    PrincipalId Actor,
    DateTimeOffset OccurredAt,
    string Kind,
    string Target,
    string Summary);

/// <summary>Where the registry keeps its records (ADR-0017): PostgreSQL in a deployment, memory in tests.</summary>
public interface IAccessStore
{
    /// <summary>
    /// True when multiple hosts may share this store (for example PostgreSQL), so <see cref="AccessRegistry"/>
    /// refreshes periodically in the background by default.
    /// </summary>
    bool SupportsSharedRefresh => false;

    Task<AccessRecords> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="changes"/> in one transaction, with the replacement rules of <see cref="AccessRecords.With"/>.</summary>
    Task SaveAsync(AccessRecords changes, CancellationToken cancellationToken = default);

    /// <summary>Removes one grant from the store so no host honors it after its next refresh.</summary>
    Task RevokeGrantAsync(TenantId tenant, PrincipalId principal, string action, string resource, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This access store does not support revoking grants.");

    /// <summary>Records an immutable audit entry for one registry change.</summary>
    Task<AccessChangeRecord> RecordChangeAsync(
        TenantId tenant, PrincipalId actor, DateTimeOffset occurredAt, string kind, string target, string summary, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This access store does not support recording access changes.");

    /// <summary>Returns all recorded registry changes for <paramref name="tenant"/> in sequence order.</summary>
    Task<IReadOnlyList<AccessChangeRecord>> LoadChangesAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AccessChangeRecord>>([]);
}

/// <summary>Registry records kept in memory, for tests and for a host without a database.</summary>
public sealed class InMemoryAccessStore : IAccessStore
{
    private readonly Lock _gate = new();
    private AccessRecords _records = AccessRecords.Empty;
    private readonly List<AccessChangeRecord> _changes = [];
    private long _nextSequence = 1;

    public Task<AccessRecords> LoadAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_records);
        }
    }

    public Task SaveAsync(AccessRecords changes, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _records = _records.With(changes);
        }

        return Task.CompletedTask;
    }

    public Task RevokeGrantAsync(TenantId tenant, PrincipalId principal, string action, string resource, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _records = _records.WithoutGrant(tenant, principal, action, resource);
        }

        return Task.CompletedTask;
    }

    public Task<AccessChangeRecord> RecordChangeAsync(
        TenantId tenant, PrincipalId actor, DateTimeOffset occurredAt, string kind, string target, string summary, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var entry = new AccessChangeRecord(_nextSequence++, tenant, actor, occurredAt, kind, target, summary);
            _changes.Add(entry);
            return Task.FromResult(entry);
        }
    }

    public Task<IReadOnlyList<AccessChangeRecord>> LoadChangesAsync(TenantId tenant, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<AccessChangeRecord> result = _changes.Where(change => change.Tenant == tenant).ToArray();
            return Task.FromResult(result);
        }
    }
}

/// <summary>Changes the registry refuses; the message says which record and why.</summary>
public sealed class AccessRecordsException(string message) : Exception(message);

/// <summary>
/// Who may call this host (ADR-0046): tenants, the principals registered in them, their grants, and the principals and groups
/// each application role reaches. Reads come from memory; every change is checked, stored, then made visible, so a change the
/// store did not keep is never in effect. When backed by a shared store (PostgreSQL), a bounded periodic refresh keeps every
/// host converged without a restart.
/// </summary>
public sealed class AccessRegistry : IDisposable, IAsyncDisposable
{
    /// <summary>Default upper bound for multi-host registry propagation when backed by a shared store.</summary>
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly IAccessStore _store;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task? _refreshLoop;
    private AccessRecords _records;

    private AccessRegistry(IAccessStore store, AccessRecords records, TimeSpan? refreshInterval)
    {
        _store = store;
        _records = records;
        if (refreshInterval is { } interval)
        {
            if (interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(refreshInterval), "The refresh interval must be positive.");
            }

            _refreshLoop = RunRefreshLoopAsync(interval, _stop.Token);
        }
    }

    public static Task<AccessRegistry> OpenAsync(IAccessStore store, CancellationToken cancellationToken = default) =>
        OpenAsync(store, store?.SupportsSharedRefresh == true ? DefaultRefreshInterval : null, cancellationToken);

    public static async Task<AccessRegistry> OpenAsync(IAccessStore store, TimeSpan? refreshInterval, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new AccessRegistry(store, await store.LoadAsync(cancellationToken).ConfigureAwait(false), refreshInterval);
    }

    public AccessRecords Records => Volatile.Read(ref _records);

    public AccessTenant? Tenant(TenantId id) => Records.Tenants.FirstOrDefault(tenant => tenant.Id == id);

    public AccessPrincipal? Principal(TenantId tenant, PrincipalId id) =>
        Records.Principals.FirstOrDefault(principal => principal.Tenant == tenant && principal.Id == id);

    public IEnumerable<Grant> GrantsOf(TenantId tenant, PrincipalId principal) =>
        Records.Grants.Where(grant => grant.Tenant == tenant && grant.Principal == principal);

    /// <summary>The roles an application's role bindings cover in a tenant.</summary>
    /// <summary>
    /// Whether the principal is named in the binding of <paramref name="role"/> on <paramref name="application"/>. A command's issuer
    /// carries no groups, so a role held only through a group does not count here.
    /// </summary>
    public bool HoldsRole(TenantId tenant, string application, string role, PrincipalId principal) =>
        Records.Roles.Any(binding => binding.Tenant == tenant && binding.Application == application && binding.Role == role && binding.Principals.Contains(principal));

    public IReadOnlySet<string> BoundRoles(TenantId tenant, string application) =>
        Records.Roles
            .Where(role => role.Tenant == tenant && role.Application == application && (role.Principals.Count > 0 || role.Groups.Count > 0))
            .Select(role => role.Role)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Reloads the full registry snapshot from the store so changes or revocations made on another host take effect.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fresh = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _records, fresh);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>
    /// Checks <paramref name="changes"/> against the registry as it would be after them, stores them, then makes them visible.
    /// A grant with a grantor must be backed by a chain of grants that ends in one installed without a grantor (ADR-0005).
    /// </summary>
    /// <exception cref="AccessRecordsException">A change is refused; nothing was stored.</exception>
    public async Task ApplyAsync(AccessRecords changes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _store.SupportsSharedRefresh
                ? await _store.LoadAsync(cancellationToken).ConfigureAwait(false)
                : Records;
            var next = current.With(changes);
            Check(next, changes, now);
            await _store.SaveAsync(changes, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _records, next);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Revokes one grant in the store and removes it from this host's in-memory snapshot.</summary>
    public async Task RevokeGrantAsync(
        TenantId tenant, PrincipalId principal, string action, string resource, CancellationToken cancellationToken = default)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.RevokeGrantAsync(tenant, principal, action, resource, cancellationToken).ConfigureAwait(false);
            var current = _store.SupportsSharedRefresh
                ? await _store.LoadAsync(cancellationToken).ConfigureAwait(false)
                : Records.WithoutGrant(tenant, principal, action, resource);
            Volatile.Write(ref _records, current);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Registers a principal in <paramref name="tenant"/> and records who made the change.</summary>
    public async Task<AccessChangeRecord> RegisterPrincipalAsync(
        TenantId tenant, PrincipalId actor, PrincipalId principalId, PrincipalKind kind, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var principal = new AccessPrincipal(tenant, principalId, kind);
        await ApplyAsync(new AccessRecords([], [principal], [], []), now, cancellationToken).ConfigureAwait(false);
        return await _store.RecordChangeAsync(
            tenant, actor, now, "principal.registered", principalId.Value, $"Registered {kind} principal '{principalId.Value}'.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Grants an action backed by <paramref name="actor"/>'s authority (ADR-0005) and records the change.</summary>
    public async Task<AccessChangeRecord> GrantAsync(
        TenantId tenant, PrincipalId actor, PrincipalId principalId, string action, string resource, DateTimeOffset? expires, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var grant = new Grant(tenant, principalId, action, resource, expires, actor);
        await ApplyAsync(new AccessRecords([], [], [grant], []), now, cancellationToken).ConfigureAwait(false);
        var expiryText = expires is { } until ? $" until {until:O}" : "";
        return await _store.RecordChangeAsync(
            tenant, actor, now, "grant.granted", $"{principalId.Value}:{action}@{resource}",
            $"Granted '{action}' on '{resource}' to '{principalId.Value}'{expiryText}.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes a grant and records who revoked it.</summary>
    public async Task<AccessChangeRecord> RevokeGrantAsync(
        TenantId tenant, PrincipalId actor, PrincipalId principalId, string action, string resource, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await RevokeGrantAsync(tenant, principalId, action, resource, cancellationToken).ConfigureAwait(false);
        return await _store.RecordChangeAsync(
            tenant, actor, now, "grant.revoked", $"{principalId.Value}:{action}@{resource}",
            $"Revoked '{action}' on '{resource}' from '{principalId.Value}'.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Binds an application role to principals and/or groups and records the change.</summary>
    public async Task<AccessChangeRecord> BindRoleAsync(
        TenantId tenant, PrincipalId actor, RoleBinding binding, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.Tenant != tenant)
        {
            throw new AccessRecordsException($"role binding tenant '{binding.Tenant.Value}' does not match '{tenant.Value}'");
        }

        await ApplyAsync(new AccessRecords([], [], [], [binding]), now, cancellationToken).ConfigureAwait(false);
        return await _store.RecordChangeAsync(
            tenant, actor, now, "role.bound", $"{binding.Application}:{binding.Role}",
            $"Bound role '{binding.Role}' on '{binding.Application}' ({binding.Principals.Count} principal(s), {binding.Groups.Count} group(s)).",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns all recorded access changes for <paramref name="tenant"/> in sequence order.</summary>
    public Task<IReadOnlyList<AccessChangeRecord>> ChangesAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
        _store.LoadChangesAsync(tenant, cancellationToken);

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_refreshLoop is not null)
        {
            try
            {
                await _refreshLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }

    private async Task RunRefreshLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Transient database failure: keep last known snapshot and retry on the next tick.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static void Check(AccessRecords next, AccessRecords changes, DateTimeOffset now)
    {
        foreach (var tenant in changes.Tenants)
        {
            if (string.IsNullOrWhiteSpace(tenant.Id.Value) || tenant.Issuers.Count == 0)
            {
                throw new AccessRecordsException($"tenant '{tenant.Id.Value}' needs an id and at least one issuer whose tokens may name it");
            }
        }

        foreach (var principal in changes.Principals)
        {
            if (string.IsNullOrWhiteSpace(principal.Id.Value) || !next.Tenants.Any(tenant => tenant.Id == principal.Tenant))
            {
                throw new AccessRecordsException($"principal '{principal.Id.Value}' names tenant '{principal.Tenant.Value}', which is not registered");
            }
        }

        foreach (var grant in changes.Grants)
        {
            var who = $"the grant of '{grant.Action}' on '{grant.Resource}' to '{grant.Principal.Value}' in tenant '{grant.Tenant.Value}'";
            if (!next.Principals.Any(principal => principal.Tenant == grant.Tenant && principal.Id == grant.Principal))
            {
                throw new AccessRecordsException($"{who} is to a principal that is not registered there");
            }

            if (string.IsNullOrWhiteSpace(grant.Action) || !ResourcePattern.IsValid(grant.Resource))
            {
                throw new AccessRecordsException($"{who} needs an action and a resource that is *, kind:* or kind:name");
            }

            if (!Backed(grant, next.Grants, now, []))
            {
                throw new AccessRecordsException(
                    $"{who} is given by '{grant.Grantor?.Value}', who does not hold {AccessActions.Grant} and '{grant.Action}' over that resource for as long");
            }
        }

        foreach (var role in changes.Roles)
        {
            var unknown = role.Principals
                .Where(id => !next.Principals.Any(principal => principal.Tenant == role.Tenant && principal.Id == id))
                .Select(id => (PrincipalId?)id)
                .FirstOrDefault();
            if (unknown is { } missing)
            {
                throw new AccessRecordsException(
                    $"role '{role.Role}' of application '{role.Application}' in tenant '{role.Tenant.Value}' names '{missing.Value}', who is not registered there");
            }
        }
    }

    /// <summary>
    /// Whether a grant's grantor held, at <paramref name="now"/>, both <see cref="AccessActions.Grant"/> and the granted action
    /// over a resource that covers it, for at least as long, through grants that are themselves backed.
    /// </summary>
    private static bool Backed(Grant grant, IReadOnlyList<Grant> grants, DateTimeOffset now, HashSet<Grant> visiting)
    {
        if (grant.Grantor is not { } grantor)
        {
            return true;
        }

        if (!visiting.Add(grant))
        {
            return false;
        }

        try
        {
            bool Holds(string action, string resource) => grants.Any(held =>
                held.Tenant == grant.Tenant && held.Principal == grantor && held.Action == action
                && ResourcePattern.Covers(held.Resource, resource)
                && (held.Expires is null || (held.Expires > now && grant.Expires is { } until && until <= held.Expires))
                && Backed(held, grants, now, visiting));

            return Holds(AccessActions.Grant, grant.Resource) && Holds(grant.Action, grant.Resource);
        }
        finally
        {
            visiting.Remove(grant);
        }
    }
}

/// <summary>Actions about access itself (ADR-0046).</summary>
public static class AccessActions
{
    /// <summary>Giving another principal a grant; a grantor needs it as well as the action it gives.</summary>
    public const string Grant = "access.grant";
}
