# 0005 — Default-deny authority; delegation and composition never widen it

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-06 (§4.3, §6.4, §11.3, §11.5); AOL §4.2, §4.3, §11.3 |

## Context

The charter states that agents must not automatically inherit all application permissions and that access is explicitly granted (Charter §13). Agents also delegate work to each other and are built from reusable traits and profiles. Each of those is a path by which authority could grow without anyone granting it.

## Decision

1. **Default deny.** Nothing is permitted unless granted. An autonomy rule that is not listed resolves to deny.
2. Agents never inherit the application's or the invoking user's permissions. They receive explicit grants, normally scoped to an execution or an assignment.
3. A grantor can grant only authority it holds and is allowed to delegate.
4. A delegatee's authority over delegated work is a **subset** of the delegator's. The delegation chain is recorded and checked at every link.
5. An agent's effective authority is the intersection of its definition's autonomy boundary, its active profile, its grants and all applicable policies.
6. Profiles and traits may **tighten** autonomy, never widen it. When combined, `deny` overrides `require approval`, which overrides `allow`. A narrower scope may restrict, never relax, a broader one unless the broader policy explicitly delegates that decision.
7. Secrets are never granted as values; agents are granted the right to invoke a capability that uses them.

## Alternatives considered

- **Role inheritance from the invoking user.** Convenient, but it makes every agent as powerful as the most powerful user who runs it.
- **Allow-by-default with deny lists.** Simpler authoring; unsafe as capabilities and tools are added over time.

## Consequences

- Authors must declare what agents may do. Studio and the compiler must make this easy (effective-autonomy views, clear diagnostics).
- The compiler can reject widening statically (AOL §11.3), and admission enforces the rest at runtime.
