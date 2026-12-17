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

/// <summary>Where the registry keeps its records (ADR-0017): PostgreSQL in a deployment, memory in tests.</summary>
public interface IAccessStore
{
    Task<AccessRecords> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="changes"/> in one transaction, with the replacement rules of <see cref="AccessRecords.With"/>.</summary>
    Task SaveAsync(AccessRecords changes, CancellationToken cancellationToken = default);
}

/// <summary>Registry records kept in memory, for tests and for a host without a database.</summary>
public sealed class InMemoryAccessStore : IAccessStore
{
    private readonly Lock _gate = new();
    private AccessRecords _records = AccessRecords.Empty;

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
}

/// <summary>Changes the registry refuses; the message says which record and why.</summary>
public sealed class AccessRecordsException(string message) : Exception(message);

/// <summary>
/// Who may call this host (ADR-0046): tenants, the principals registered in them, their grants, and the principals and groups
/// each application role reaches. Reads come from memory; every change is checked, stored, then made visible, so a change the
/// store did not keep is never in effect.
/// </summary>
public sealed class AccessRegistry
{
    private readonly IAccessStore _store;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private AccessRecords _records;

    private AccessRegistry(IAccessStore store, AccessRecords records)
    {
        _store = store;
        _records = records;
    }

    public static async Task<AccessRegistry> OpenAsync(IAccessStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new AccessRegistry(store, await store.LoadAsync(cancellationToken).ConfigureAwait(false));
    }

    public AccessRecords Records => Volatile.Read(ref _records);

    public AccessTenant? Tenant(TenantId id) => Records.Tenants.FirstOrDefault(tenant => tenant.Id == id);

    public AccessPrincipal? Principal(TenantId tenant, PrincipalId id) =>
        Records.Principals.FirstOrDefault(principal => principal.Tenant == tenant && principal.Id == id);

    public IEnumerable<Grant> GrantsOf(TenantId tenant, PrincipalId principal) =>
        Records.Grants.Where(grant => grant.Tenant == tenant && grant.Principal == principal);

    /// <summary>The roles an application's role bindings cover in a tenant.</summary>
    public IReadOnlySet<string> BoundRoles(TenantId tenant, string application) =>
        Records.Roles.Where(role => role.Tenant == tenant && role.Application == application).Select(role => role.Role).ToHashSet(StringComparer.Ordinal);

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
            var next = Records.With(changes);
            Check(next, changes, now);
            await _store.SaveAsync(changes, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _records, next);
        }
        finally
        {
            _writes.Release();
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
