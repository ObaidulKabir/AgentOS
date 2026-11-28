# 0024 — Invalidation follows lineage; policy decides the response

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-10 (§6.3); Domain Model §5.4 |

## Context

Sources change: an artifact gets a new version, a document is edited or retracted, a record is redacted. Work built on the old content may now be wrong. Silently ignoring this produces outdated outputs; automatically re-running everything downstream wastes money and can repeat side effects.

## Decision

1. When a source's content changes or it is retracted, its content hash changes or a tombstone is recorded.
2. The Context Service walks **lineage**: derivatives keyed to the old hash become stale; entries referencing it are marked superseded; frame manifests that included it are flagged.
3. It emits `Context.Invalidated` for each affected consumer: work items that consumed the source, spaces holding it, knowledge promoted from it.
4. The response is **policy**, not automatic re-execution: notify, mark downstream work for review, re-run, or ignore. The default for already accepted downstream outputs is to flag them for review.
5. Frame reuse across steps ends as soon as a referenced entry is invalidated.

## Alternatives considered

- **No invalidation.** Cheapest; outputs silently go stale.
- **Automatic downstream re-run.** Always current, but costly and unsafe when downstream work had external effects.

## Consequences

- Lineage must be recorded for every entry and derivative; this is already required for provenance (ADR-0019).
- Applications should declare invalidation policies for their key artifacts; the defaults are conservative.
