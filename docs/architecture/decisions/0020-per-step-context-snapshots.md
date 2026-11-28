# 0020 — Each agent step reads a snapshot of shared context

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-04 (§6.1); resolves Domain Model Q5 |

## Context

Many agents read and write shared execution context concurrently. With live views, an agent's information can change partway through its reasoning, and no one can later reconstruct what it saw. With global snapshots across executions, wider-scope knowledge would need a global sequencer, which ADR-0016 rules out.

## Decision

1. Shared **execution-scoped** context (artifacts, space conversation, shared execution entries) is read as of the execution **sequence number** fixed at the start of resolution. Everything committed up to it is visible; nothing after it is.
2. Writes by others during a step become visible at the agent's **next** step. Nothing changes under an agent mid-step.
3. An agent that needs newer information may re-resolve. That creates a new frame with a new snapshot, recorded as such.
4. **Wider-scope** knowledge (application, tenant) is eventually consistent across executions. Its staleness is bounded by the view's declared freshness.

## Alternatives considered

- **Live views.** Always current, but not reproducible and prone to reasoning over half-updated state.
- **Snapshot per assignment.** Fewer resolutions, but long assignments would work on badly outdated information.

## Consequences

- A frame is reproducible from its manifest: snapshot ID plus sequence number identifies exactly what was visible.
- Long steps may act on slightly stale data. Agents and views can re-resolve when it matters, and invalidation (ADR-0024) flags work built on superseded inputs.
