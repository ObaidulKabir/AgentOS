# 0033 — Response caching is off by default and never used for mandatory evaluation or remediation

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-12 (§13); resolves Runtime Q7 |

## Context

Caching model responses can save significant cost for repeated calls. It also changes behaviour: a cached evaluation is not a fresh independent check, and a cached producer call during remediation would return the same failing output.

## Decision

1. Response caching is **off by default**.
2. It may be enabled **per capability by policy** for calls whose purpose tolerates reuse, such as embeddings, classification or extraction with deterministic settings.
3. It is **never** used for evaluations of mandatory gates, calls with external side effects, or producer calls during remediation (`revise`, `retry`, `escalate model`).
4. The cache key is the allocation (offering and settings), a hash of the assembled frame **content** (entries with versions and hashes, excluding snapshot identifiers) and the capability version.
5. Caches are per tenant. Cache hits are journaled (ADR-0014) and visible in cost reports and the Explain API.
6. Provider-side prefix caching is not response caching and is allowed everywhere.

## Alternatives considered

- **Cache everything with identical inputs.** Cheapest, but breaks independent evaluation and remediation.
- **No response caching at all.** Simplest, but wastes money on genuinely repeatable calls such as embeddings.

## Consequences

- Teams must opt in per capability to benefit from caching.
- Reproducibility of cached calls depends on the frame content hash being complete.
