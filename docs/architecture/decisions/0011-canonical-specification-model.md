# 0011 — The Canonical Specification Model is the source of truth, and each declaration maps to one domain object

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | AOL AOL-02 (§4.1), AOL-09 (§10); Domain Model §1.3 Definition layer |

## Context

The charter locks that code-first, visual and programmatic authoring share one canonical specification representation, and that YAML/JSON are serialization formats only (Charter §6.3). This ADR fixes the shape of that representation and its relation to the domain model.

## Decision

1. The **Canonical Specification Model (CSM)** is a typed graph of domain-model definition objects. It is the source of truth; AOL text, the visual designer and the SDKs are editors of it.
2. Each AOL declaration compiles to exactly **one** definition object of the domain model. The language has no constructs without a domain meaning.
3. Every declaration has a **stable ID** that survives renames and moves.
4. The CSM has a canonical JSON serialization with a published, versioned schema; semantically equal specifications serialize to identical bytes and therefore identical hashes.
5. Comments and formatting are kept as attached trivia; visual layout is stored outside the CSM and never affects semantics or hashes.
6. Round-trip guarantees: `text → CSM → text` is semantically identical (byte-identical for formatted input); `CSM → text → CSM` is identical; text and designer have equal expressive power, and constructs the designer cannot edit natively are shown as embedded text, never dropped.

## Alternatives considered

- **AOL text as the source of truth, designer generating text.** Merge conflicts between visual and text edits, and comments lost on regeneration.
- **Designer-owned model with text export.** Code-first users become second-class.

## Consequences

- The CSM schema becomes a public contract with its own versioning.
- The compiler must be built as a library serving CLI, IDE, Studio and the deployment service.
- The exact set of keywords (AOL-03) remains proposed; this ADR locks only the one-declaration-one-object rule.
