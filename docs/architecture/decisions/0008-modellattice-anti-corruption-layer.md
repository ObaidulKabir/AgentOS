# 0008 — ModelLattice is consumed through an anti-corruption layer with local projections

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-09 (§8.2); Runtime §6.2, §9.2, §12.2 |

## Context

The charter locks that ModelLattice and Agent OS keep independent domain models and contracts, that ModelLattice stays the authoritative intelligence source while selected metadata may be cached, and that connection resolution and inference are separate (Charter §11). This ADR fixes how that is done.

## Decision

1. A dedicated **ModelLattice adapter** is the only component that knows ModelLattice's contracts (REST and MCP). No ModelLattice type appears in any other Agent OS context.
2. Agent OS keeps local **projections**: `Model` and `ModelOffering`. Each carries the ModelLattice source version and fetch time.
3. Every allocation records the projection version it used, so a decision can be explained later even if ModelLattice data has changed.
4. `Provider` (connection, credentials scope, quotas) is an Agent OS operational object configured per environment. The Resource Manager resolves connections; the Inference Gateway only executes calls.
5. The execution plane keeps the projections needed by active allocations, so running executions continue if ModelLattice is temporarily unavailable.

## Alternatives considered

- **Use ModelLattice types directly.** Less code now, but every ModelLattice change would ripple through planning, budgeting and audit.
- **Replicate ModelLattice fully.** Removes the dependency at runtime, but duplicates a product and its data ownership.

## Consequences

- An adapter and a cache must be built and kept in sync with ModelLattice versions.
- Selection can use slightly stale data; the recorded projection version makes that visible and auditable.
