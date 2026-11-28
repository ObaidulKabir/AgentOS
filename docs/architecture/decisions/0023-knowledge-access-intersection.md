# 0023 — Knowledge-source access is the intersection of agent and initiator permissions

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-08 (§7.2); builds on ADR-0005, ADR-0009 |

## Context

Enterprise knowledge sources have their own permissions, such as document ACLs. An agent acting for a user could otherwise reveal documents that user is not allowed to read, or read documents its own grants do not cover. Both are common real-world leaks in assistant products.

## Decision

1. Each knowledge source binding declares an access mode.
2. For `on-behalf-of-initiator` sources:

   > effective access = agent's grants ∩ the initiating principal's permissions in the source

   Access is **never** the union of agent and user permissions.
3. For `agent-only` sources, only the agent's grants apply. Everything the agent produces from them carries the source's labels (ADR-0009), so the results are readable only by principals cleared for those labels, including the initiator.
4. Source ACLs are mirrored as labels at sync time and re-checked live where the source supports it.

How the initiator's identity is propagated to each source type (delegated tokens, ACL mirroring, live checks) is not part of this decision (Context OS Q6).

## Alternatives considered

- **Agent permissions only, everywhere.** Simple, but lets users reach documents through an agent that they could not open themselves.
- **User permissions only.** Matches the user's view, but agents would then hold whatever access their most privileged user has, contradicting ADR-0005.

## Consequences

- Agents are sometimes less helpful than their grants would allow, because a particular user cannot see a document. That is intended.
- ACL mirroring must be kept current; stale mirrors are mitigated by live re-checks where available.
- Applications that need shared knowledge for all users bind those sources as `agent-only` and rely on label propagation.
