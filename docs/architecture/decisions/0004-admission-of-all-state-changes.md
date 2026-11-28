# 0004 — All state changes go through one admission pipeline

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-05 (§2.7); AOL AOL-07 (§8.3); Runtime RT-04 (§4) |
| Clarified by | [ADR-0021](0021-memory-write-paths.md): memory readable only by its owning agent is not authoritative runtime state |

## Context

Bounded autonomy (P5) means agents may reason and decide, while the OS keeps authority over execution. That needs a mechanism, not a guideline. Reactions, OS services, humans and extensions also change state, and if any of them had a side door, governance would be only as strong as its weakest path.

## Decision

1. Every change to authoritative runtime state is caused by a **command**. Agents, reactions, extensions, OS services and humans all issue commands; none writes state directly.
2. Every command passes the same **admission pipeline**, owned by the execution kernel. It covers envelope validation, deduplication, authentication, permission, state validity, autonomy, policy, budget and approval routing, then apply.
3. Ordering constraints that are locked:
   - deduplication happens before any side effect,
   - **permission is checked before state validity**, so rejections do not reveal whether a target exists,
   - approval routing comes after every other check, and a parked command is re-admitted from the permission stage when approved.
4. Admission uses only bounded-cost, local evaluation. It never calls a model or an external service.
5. Every decision records the stage and rule that decided it. Rejections are events the issuer can read.

The exact list of stages may be refined by later ADRs as long as these constraints hold.

## Alternatives considered

- **Policy enforced in agent code or prompts.** Not enforceable; one prompt injection bypasses it.
- **Separate paths for trusted issuers (OS services, reactions).** Faster, but it creates exactly the side doors this decision removes.

## Consequences

- Governance can be audited in one place, and "why was this allowed?" always has an answer.
- Admission sits on the hot path, so policies and guards must stay bounded-cost (supports the AOL expression design, ADR-0010).
- OS services are command issuers and event consumers, never writers, which keeps them replaceable.
