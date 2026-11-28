# 0018 — Context entries are references; derivatives are regenerable cache reached only through authorized entries

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-01 (§2.2, §2.3) |

## Context

Agents need the same documents, artifacts and conversations in many forms: chunks for retrieval, embeddings for similarity, summaries for tight budgets. If each form were stored as an independent copy, they would drift from their sources, labels would be lost, and erasure and invalidation would have to chase copies.

## Decision

1. A `ContextEntry` is a **reference** to a source (artifact version, memory record, knowledge passage, interaction, tool result) with its content hash, labels, trust level, provenance, freshness and retention. It is not a copy.
2. A **derivative** (chunk, summary, embedding, extracted fields, translation) is keyed by (source content hash, derivation method, method version). It is never authoritative and can always be regenerated from its source.
3. Derivatives are reused within a tenant across executions, and never across tenants.
4. A derivative carries the maximum label of its inputs (ADR-0009).
5. Derivatives are **never read directly**. A consumer reaches one only through an entry it is authorized to read. Sharing a cached derivative between entries in different spaces never grants access through either entry.

## Alternatives considered

- **Copy content into each context space.** Simple reads, but copies drift, multiply storage and escape invalidation and erasure.
- **Recompute derivatives on every resolution.** Always fresh, but repeats paid model work on every step.

## Consequences

- Invalidation and erasure work by following references and hashes (ADR-0024).
- Cache hits save cost; the cache must be partitioned by tenant.
- When a derivation method changes version, derivatives are regenerated lazily or by migration.
