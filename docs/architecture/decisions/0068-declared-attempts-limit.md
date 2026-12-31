# 0068 — An application declares its model-call attempt limit with `attempts max N`, and a policy may only lower it

| Field | Value |
|---|---|
| Status | Proposed; implemented for review |
| Date | 2026-12-31 |
| Affects | AOL application and policy declarations; Canonical Specification Model (`ApplicationVersionCsm`, `CsmPolicy`); `Deployment`; `StandardLoop` / `LocalWorkRunner`; `aos run` and the API worker |
| Builds on | [ADR-0005](0005-default-deny-and-non-widening-delegation.md), [ADR-0010](0010-aol-total-specification-language.md), [ADR-0011](0011-canonical-specification-model.md), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md), [ADR-0045](0045-aopkg-package-format.md), [ADR-0048](0048-transport-fallback-chain.md) |
| Work | `AOS-W-DECLARED-RETRY-LIMIT` |

## Context

The runtime records each failed model-call attempt and stops trying that offering after a host limit, default 3. An application could not declare that limit, and a policy could not tighten it.

A contract already writes `retry max N` for extra tries after the first. The declared model-call limit is a total number of tries, so it needs different words.

## Decision

1. **AOL syntax.** Inside `application` and inside `policy`, the limit is `attempts max N`. `N` is the total number of tries of one model call on one offering. `attempts` and `max` are ordinary identifiers, so no reserved word is added.
2. **Compile-time check and CSM.** The checker rejects `N < 1` (`AOL3054`). The parser rejects a number outside a 32-bit integer, including a value that would otherwise wrap (`AOL3054`), and a second `attempts max` in the same application or policy (`AOL3055`). `ApplicationVersionCsm` and `CsmPolicy` carry `MaxModelCallAttempts` and leave the field out when it is empty, so a package built before this change still opens.
3. **Effective limit at deployment.** An undeclared application keeps the host default. Each policy limit lowers the effective limit to the minimum. A higher policy limit never raises the application's limit.
4. **Every model call uses that limit.** The plan, split work, tool turns, gate judges and outcome judges all use it. After an offering uses up its attempts, a fallback chain still moves to the next offering (ADR-0048). Waiting longer between tries is out of scope.

## Alternatives considered

- **Reuse `retry max N`.** Rejected: in a contract that already means extra tries after the first.
- **Let a policy raise the limit.** Rejected: a policy tightens governance and never loosens it (ADR-0005).

## Consequences

- Applications declare how many times a model call may fail, and packages carry that number.
- Policies can lower the limit without changing the application body.
- Back-off between automatic retries stays a later item.
