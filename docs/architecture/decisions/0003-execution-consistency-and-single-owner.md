# 0003 — The execution is the consistency boundary, with a single fenced owner and atomic state-and-event commits

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-04 (§2.6), §12.5; Runtime RT-01 (§3.2), RT-02 (§3.4), §3.5 |

## Context

The charter locks "authoritative state with durable event history" and requires concurrency control and recovery (Charter §3, §8.4). Invariants such as dependency readiness, gate status and budget totals must hold across many concurrent agents. Distributed locking across all runtime objects would be slow and fragile; full eventual consistency would make those invariants unenforceable.

## Decision

1. All runtime state of one execution is strongly consistent. Across executions and bounded contexts, consistency is eventual, through events.
2. Each active execution has exactly **one owning kernel node** at a time, held by a lease with an increasing epoch. Every write carries the epoch and the store rejects stale epochs (fencing).
3. The owner processes the execution's commands **serially**, producing a total, gap-free event order.
4. The state change, its events and the idempotency record commit in **one transaction**. Events are distributed through a transactional outbox. The state store's event log is the record of truth.
5. Runtime state is stored directly with a complete event log. Full event sourcing is allowed inside a subsystem but not required.

## Alternatives considered

- **Pure event sourcing everywhere.** Strong audit story, but rebuild cost, snapshot management and schema evolution overhead for every domain; the charter explicitly does not require it.
- **Optimistic concurrency without an owner.** Works at low contention; with many agents in one execution it produces retry storms on hot objects such as budgets.
- **Publish to the broker first, then update state.** Risks state and events disagreeing after a crash.

## Consequences

- Invariants are enforced with ordinary transactional code.
- One execution's command throughput is bounded by one node. Agent steps are far slower than command processing, so this is acceptable; very large executions may need sub-partitioning later (Runtime Q3).
- The state store must support transactions and fencing; this constrains infrastructure choices (see ADR-0017).
