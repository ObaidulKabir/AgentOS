# 0019 — One context resolution pipeline, with authorization pushed down before retrieval

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-02 (§3), CX-03 (§3.1, §3.2) |

## Context

Context is built by the standard reasoning loop, behavior extensions, evaluators and the planner. If each built context its own way, permissions, labels, freshness and provenance would be enforced unevenly. The most common failure in retrieval systems is fetching broadly and filtering afterwards, which leaks information through rankings, counts and timing, and fails the moment one code path forgets the filter.

## Decision

1. Every context request runs the same pipeline: **Scope → Authorize → Retrieve → Rank → Fit → Assemble → Record**.
2. The consumer's effective access is computed once per resolution (grants, autonomy, view filters, policies, residency and, where required, initiator permissions per ADR-0023) and **pushed down into every store** as a filter. Unauthorized content is never retrieved, scored, embedded or summarized for that consumer.
3. **Post-filtering is not allowed.**
4. For **live sources**, which cannot evaluate Agent OS filters, the pushed-down filter is the source's own authorization under the identity its access mode requires. Results are labelled and checked against the consumer's clearance in the Tool Gateway before they reach the resolver. Policy may forbid live sources above a given sensitivity.
5. At scope time, artifacts produced by other principals are included only when their quality status is `Passed` or `Waived`, unless the view explicitly includes drafts.
6. Every resolution records a manifest (snapshot, entries with versions and hashes, derivatives used, omissions with reasons, cost), and its ID is journaled with the step (ADR-0014).

Ranking, retrieval and compression strategies are pluggable behind contracts; their algorithms are not part of this decision.

## Alternatives considered

- **Retrieve broadly, then filter.** Simpler stores, but leaks and fragile.
- **Per-caller pipelines.** More flexibility, uneven enforcement.

## Consequences

- Every store behind the Context Service must support filtered queries (metadata, full-text, vector). This constrains store choices (ADR-0017 MVP uses PostgreSQL for all three).
- Live sources depend on the source's own permission model; they are treated as weaker isolation.
- The Explain API can answer "why did the agent see this?" for every step.
