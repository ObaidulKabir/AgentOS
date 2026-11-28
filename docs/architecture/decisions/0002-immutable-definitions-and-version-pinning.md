# 0002 — Immutable published definitions, identity references and version pinning

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-02 (§2.4), DM-03 (§2.5); Runtime RT-12 (§10.6) |

## Context

Agent applications must be reproducible and auditable (Charter §18.10). If a definition can change after deployment, or an execution can silently switch versions, no one can say which specification produced an outcome. Objects in different bounded contexts also need a rule for how they refer to each other.

## Decision

1. A **published** definition (application version, agent definition, contract, policy, …) never changes. A correction is a new version.
2. A `Deployment` pins exactly one `ApplicationVersion`. An `Execution` inherits that pin for its whole life.
3. Version ranges are resolved at packaging time and recorded in the package lock. Execution never sees an unresolved range.
4. Objects in different aggregates reference each other **by identity only**, never by containment.
5. A running execution is never upgraded in place. Moving to a new version means starting a new execution, which may be seeded from a checkpoint of the old one (accepted artifacts and selected knowledge by reference; no in-progress work).

## Alternatives considered

- **Mutable definitions with change history.** Easier hot-fixes, but every past execution becomes harder to explain, and caches and compiled policy bundles need invalidation.
- **In-place execution migration.** Useful for very long executions, but requires state transformation rules per version pair. Deferred; it would need its own ADR.

## Consequences

- Every outcome is traceable to an exact specification and lock.
- Urgent fixes for long-running executions require a new execution, which may lose in-progress work. Applications with long executions should design checkpoints that seed well.
- Storage grows with versions; retention of withdrawn versions follows the audit retention policy.
