# 0067 — Apply an agent's assignment spend cap when admitting a model call

| Field | Value |
|---|---|
| Status | Proposed; implemented for review |
| Builds on | [ADR-0005](0005-default-deny-and-non-widening-delegation.md), [ADR-0007](0007-hierarchical-reserve-commit-budgets.md), [ADR-0037](0037-autonomy-action-vocabulary-mapping.md), [ADR-0048](0048-model-fallback-chains.md) |
| Work | `AOS-W-DELEGATE-AND-AGENT-SPEND` |

## Context

Market Brief declares a USD spend cap in each agent's autonomy block. The application's money budget alone cannot enforce either agent's limit.

## Decision

- Read unconditional `allow spend <= N USD per assignment` from effective agent autonomy. The smallest composed cap wins. An unreadable rule blocks new model-call reservations at the budget stage. Spend limits do not grant any action or change the delegation handshake.
- An assignment is one principal's work on one work item in one execution. Charge each call to the issuer of its intent, irrespective of who later records the result. Check the cap as well as the existing application budgets, from the same execution revision that the intent must commit against.
- A call counts at actual cost when known; otherwise it keeps its reservation. An abandoned transport attempt releases its reservation when a replacement intent commits. A provider overrun still settles and stops subsequent reservations that no longer fit.
- Keep the caller in the model-call journal. Recover it for old PostgreSQL calls from their intent events when attribution is unambiguous. If an earlier call might belong to the agent and its spend cannot be determined, do not treat it as free.
- When choosing a default reservation, use no more than the agent's readable cap. Explicit reservations go to admission unmodified. Judges keep the application's default because they run under a separate principal.

This covers model calls. It does not change application accounting for external delegations, add profile-specific autonomy enforcement, or impose a hard stop on a provider that's already running a call.
