# 0021 — Memory write paths: private memory is journaled; anything others can see is a command; conversation has one source

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-05 (§4.3, §4.4), CX-09 (§4.2); clarifies ADR-0004 |

## Context

ADR-0004 requires that every change to **authoritative runtime state** is an admitted command. Agents write working notes and scratch constantly. Treating each private note as a kernel command would make the kernel a bottleneck without making anything safer, because no other principal reads that memory and the OS does not base decisions on it. On the other hand, writes that others can see must be governed, and the domain model forbids moving memory to a wider scope except through promotion (Domain Model §7.3).

## Decision

1. **Working memory and execution scratch** are private to one agent. They are written through the Memory Interface, recorded by the supervisor in the step journal (ADR-0014) and stored by the Context Service, **without a kernel command per write**. They are not authoritative execution state.
2. Any write that another principal could read is a **command**:
   - artifacts: `PublishArtifact`,
   - space messages: `PostInteraction`,
   - any entry added to a shared context (execution, space, application, tenant): `PromoteMemory`,
   - redaction: `RedactContextEntry`.
3. Adding to a shared context **is** a promotion. It requires a promotion rule: AOL's `write <space>` declares an ungated rule, and `promote … to … when …` declares a gated one. Without a rule, no write into a shared space is possible.
4. Promotion never lowers labels; broader exposure of restricted content requires declassification (ADR-0009).
5. **Conversation history** has one source of truth: the Coordination Broker's interaction log. The Context Service projects it into entries and derivatives and keeps no second copy.

This **clarifies** ADR-0004: "authoritative runtime state" excludes memory that only its owning agent can read. It does not create any path by which state visible to others changes without admission.

## Alternatives considered

- **Every memory write is a command.** Uniform, but adds kernel load per note and no safety benefit.
- **Agents write directly into shared spaces.** Fast collaboration, but bypasses admission and the promotion invariant.

## Consequences

- Kernel load stays proportional to shared activity, not to agent note-taking.
- Private memory is still recoverable and auditable through the journal.
- Authors must declare `write` rules for shared spaces; forgetting one shows up as a compile-time or admission error, not a silent leak.
