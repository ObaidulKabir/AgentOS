# 0029 — Adaptive changes happen at step boundaries, with hysteresis, as admitted commands

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-06 (§7); Charter P8, §14.1 |

## Context

The charter wants applications to adapt to budget pressure, quality failures, latency and provider changes (P8, §14.1), while staying governed. Unconstrained adaptation can flap between options, change behaviour mid-reasoning, or bypass governance.

## Decision

1. Adaptive changes (profile switches, reallocations, reoptimization) are **commands** and pass admission (ADR-0004).
2. They take effect only at **step boundaries**, never in the middle of a step.
3. **Hysteresis**: a change requires its trigger to persist past a threshold and a minimum interval since the last change for the same work.
4. Every change is subject to the feasibility filter (ADR-0026) and dominance (ADR-0006), and degradation may never drop a mandatory gate, lower a fidelity floor or skip a required approval.
5. Every change records its trigger, the previous and new allocation and the expected effect, so its benefit can be measured.

## Alternatives considered

- **Immediate switching on any trigger.** Responsive, but flaps and changes behaviour mid-reasoning.
- **No runtime adaptation.** Predictable, but wastes budget and misses deadlines when conditions change.

## Consequences

- Adaptation is slightly slower than it could be, by at most one step.
- Adaptive behaviour is auditable and its value measurable.
