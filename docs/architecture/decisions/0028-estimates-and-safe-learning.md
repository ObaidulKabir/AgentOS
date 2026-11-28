# 0028 — Estimates are distributions learned safely from per-tenant history; people are never ranked

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-03 (§4.1–§4.3), RQ-13 (§4.4); resolves Domain Model Q13 |

## Context

Optimization (ADR-0027) needs estimates of cost, latency and acceptance probability. Learning them from history improves decisions but creates risks: lucky early samples dominating, stale data after provider changes, data leaking between tenants, and a feedback loop in which producers that are good at passing a particular evaluator, rather than at the task, are favoured over time.

## Decision

1. Cost, latency, steps, tool calls, first-pass acceptance and remediation success are estimated as **distributions** (at least p50 and p90 with sample counts) per (capability or agent profile, offering, artifact type).
2. **Priors** come from ModelLattice intelligence (ADR-0008) and capability cost profiles. **Updates** shrink toward the prior when samples are few. Observations **decay** over time. A ModelLattice change to an offering widens or resets its estimates.
3. History is kept and used **per tenant**. Cross-tenant learning requires explicit opt-in and a separate decision.
4. **Evaluator gaming is countered**: acceptance estimates are corrected with human audit results where available; audit disagreement is tracked per producer–evaluator combination; a combination whose audited disagreement exceeds the evaluator's calibration is flagged and excluded from learning until reviewed.
5. Human reviewer and approver data is used **only for capacity planning**. It is never used to score, rank or route people by quality. Changing this requires a new ADR and legal review.

The estimation algorithms themselves are not part of this decision (Resource & Quality Q1).

## Alternatives considered

- **Static estimates from ModelLattice only.** No learning risk, but ignores how models behave on each tenant's actual work.
- **Global learning across tenants.** More data, but leaks tenant behaviour and conflicts with isolation.

## Consequences

- Estimates start rough and improve with usage.
- Audit sampling (ADR-0031) becomes an input to optimization, not just to quality reporting.
