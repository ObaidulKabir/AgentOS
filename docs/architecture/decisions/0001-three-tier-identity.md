# 0001 — Three-tier identity: Definition, Logical Entity, Instance

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-01 (§2.2), §4.6, §12.2; Runtime §8.5, §10.3 |

## Context

The charter requires that agent identity stays distinct from agent instance identity, and that a durable logical agent can exist without a permanently running process (Charter §7.1, §9.1). Without a precise rule, permissions, memory and audit history would attach inconsistently to types, to running processes, or to both, and recovery or migration would change "who" an agent is.

## Decision

Every agent exists in three tiers:

1. **Definition** (`AgentDefinition`): the immutable, versioned type.
2. **Logical entity** (`Agent`): the identity that acts as a principal. It holds permissions, memory, assignments and history. Scoped to one execution by default, or persistent.
3. **Instance** (`AgentInstance`): one activation on a host. It holds no authority of its own and acts *as* its logical agent.

Permissions, memory, assignments and audit records attach to the logical entity only. Restarting, suspending, resuming, migrating or replacing an instance never changes the logical agent's identity. The same pattern is used, with fewer tiers, for objectives, collaboration spaces and quality gates.

## Alternatives considered

- **Two tiers (definition and instance).** Simpler, but then a crash or a pooled worker changes the agent's identity, breaking audit continuity and memory ownership.
- **Long-running processes as identity.** Contradicts Charter §9.1 and makes cost scale with idle time.

## Consequences

- Recovery and pooling are straightforward: a replacement instance continues as the same agent.
- Every runtime API has to say which tier it addresses. SDKs and the Explain API must present the distinction clearly.
- Persistent agents need explicit rules for memory isolation across executions (Domain Model §4.6).
