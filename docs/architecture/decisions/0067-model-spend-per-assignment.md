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
- When choosing a default reservation, use the application's share for one call or what is left of the agent's readable cap, whichever is less. What is left is the cap minus what the agent's calls on this work item count for so far, read from the journal. Explicit reservations go to admission unmodified. Judges keep the application's default because they run under a separate principal.
- Do not start a call when less is left than the agent's dearest call on this work item counts for. The loop then asks for that amount. It does not fit, so admission refuses the call with `assignment-spend-exhausted` and records it. This also stops the agent when nothing is left.

## Reservation size

The first version reserved the whole cap for every call when the application's share was not lower than the cap. Any reported cost then refused the second call: Market Brief stopped after its first search, with 0.00012 USD spent of 2 USD. The owner chose the rule above on 2027-01-01, before v0.2.0. The alternatives were:

- **What is left, without the guard.** A call could start with almost nothing left, so the last call would often go over the cap.
- **A fixed smaller share of the cap.** A call that reports no cost would count for too little, and the cap could be passed without anyone seeing it.
- **The highest price the call can have**, from its token prices and output limit. This is the strongest, but many setups do not give those numbers. It can be added later.

The check at admission did not change, so these cases hold:

- **Calls at the same time.** Each reservation commits against the revision it was checked on.
- **Unknown cost.** The call keeps its reservation. If that was all that was left, the next call is refused.
- **A restarted host.** It works out the same amount, because it uses only the journal.

## Limits

A reservation is not the price of the call. A call that costs more than was left still settles, and takes the agent over its cap by the difference. It is then the agent's last call on that work item. The guard makes this less likely, but cannot prevent it for a call dearer than all before it.

The application's own `money` limit is still split into equal shares, and can refuse a second call in the same way (`money-exhausted`), for example when the application has one work item. This decision does not change that.

This covers model calls. It does not change application accounting for external delegations, add profile-specific autonomy enforcement, or impose a hard stop on a provider that's already running a call.
