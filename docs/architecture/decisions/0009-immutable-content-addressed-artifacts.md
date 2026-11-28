# 0009 — Artifact versions are immutable, content-addressed and passed by reference

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-10 (§7.4); AOL §4.6 (`Ref<A>`); Runtime §8.2 Artifact Interface |

## Context

Artifacts are how agents exchange information (Charter §5.1), and quality gates, lineage and audit all depend on knowing exactly which content was produced, evaluated and consumed.

## Decision

1. An `Artifact` is a logical product; each `ArtifactVersion` is an immutable revision.
2. Content is stored by **content address** (hash). The hash must match the content.
3. Artifacts are passed by reference (`Ref<A>`) to a specific version or through a selector that is resolved and recorded at read time. Consumers read through the Artifact or Context interfaces, which record provenance.
4. Staged content is invisible to others until its publication command is admitted.
5. A version's access labels are at least as restrictive as its most restrictive input, unless an authorized declassification is recorded.
6. Consumers that require accepted inputs never receive a version whose quality status is `Unevaluated` or `Failed`.

## Alternatives considered

- **Mutable documents with edit history.** Familiar, but a gate verdict could describe content that no longer exists.
- **Pass content by value in messages.** Simple for small payloads; loses lineage and duplicates large content.

## Consequences

- Deduplication and integrity checks come for free from content addressing.
- Every revision is a new version, so storage grows; retention policy governs cleanup of superseded versions.
- Label propagation can over-restrict derived artifacts; declassification needs a governed workflow.
