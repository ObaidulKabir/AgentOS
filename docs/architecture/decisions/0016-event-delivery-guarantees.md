# 0016 — Event Fabric guarantees: per-execution total order, at-least-once delivery, effectively-once transitions

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Runtime RT-03 (§5.3), §5.4; Domain Model Q9; AOL §8.3 |

## Context

The charter calls for durable publication, routing, correlation, replay, versioning and reliable delivery (Charter §8.2), and leaves the exact guarantees open (Charter §17 "Event Fabric"). Stronger guarantees (global order, exactly-once delivery) are expensive or impossible in a distributed system; weaker ones push complexity onto every consumer.

## Decision

1. An event is durable once its transaction commits (ADR-0003).
2. Events of one execution have a **total, gap-free order**. There is **no** guaranteed order across executions; cross-execution coordination uses commands and correlation IDs.
3. Delivery to every subscriber is **at-least-once**; duplicates carry the same event ID.
4. State transitions are **effectively-once** because every command carries an idempotency key the kernel deduplicates. Reactions derive keys from reaction identity, statement position and triggering event ID.
5. Any subscriber can **replay** a retained stream from any position and receives the same events in the same order.
6. Events carry `type` and `typeVersion`. Adding optional fields is compatible; any other change is a new version. Stored events are never rewritten; **upcasters** convert on read. Publishing a version no deployed subscriber understands is a deployment error.
7. Subscribers pull at their own pace; a slow subscriber never blocks the kernel.

## Alternatives considered

- **Global total order.** Simplifies reasoning for some consumers, but forces a single sequencer for the whole installation.
- **Exactly-once delivery.** Not achievable end to end without coordination with every consumer; idempotent commands give the same practical outcome.

## Consequences

- Consumers must be idempotent and keep their own checkpoints. SDKs should make this the default.
- Event schemas become long-lived contracts; upcasters must be maintained for retained versions.
- The guarantee holds for any future broker; replacing the PostgreSQL-backed fabric (ADR-0017) must preserve it.
