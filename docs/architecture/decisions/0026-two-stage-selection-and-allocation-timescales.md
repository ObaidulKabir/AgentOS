# 0026 — Two-stage selection at three timescales, with a joint evaluator plan

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-01 (§3.2), RQ-02 (§3.1), §3.3; implements ADR-0006 dominance |

## Context

ADR-0006 requires that no allocation violates a hard constraint or makes a mandatory gate infeasible, whatever its score. If constraints were penalties inside a scoring function, a high enough score could still win. Model intelligence from ModelLattice is also too slow and too rich to query on every step.

## Decision

1. Selection is **two-stage**: a **feasibility filter** (capability conformance, hard constraints, policy, independence of every mandatory gate the work feeds, remaining budget, provider health and quota), then **scoring** among feasible candidates only. An excluded candidate can never win.
2. No feasible candidate produces an explicit `Allocation.Infeasible` event with reasons; policy decides what follows.
3. Allocation runs at three timescales:
   - **Deployment**: candidate sets per requirement, using ModelLattice projections, environment providers and policy.
   - **Assignment**: the choice of agent, profile, offering, providers and reservation.
   - **Step**: transport fallback along the binding's fallback chain only. Quality-driven changes never happen at step time.
4. Because independence depends on both producer and evaluator, the producer's allocation records an **evaluator plan**: the evaluator candidates that satisfy each gate's independence level. At evaluation time the evaluator is chosen from that plan. If none is available, the criterion is `Inconclusive` and escalates; the independence level is never lowered silently.
5. Every allocation records candidates, exclusions with reasons, scores, estimates, projection and registry versions, and the objective function used.

## Alternatives considered

- **Constraints as penalties in one score.** Simpler, but mandatory quality becomes negotiable.
- **Choose evaluators independently at evaluation time.** Simpler, but independence can turn out impossible after the work is done.

## Consequences

- ModelLattice is off the hot path; candidate sets must be refreshed when projections change.
- Some work becomes explicitly infeasible instead of quietly running on a non-compliant option.
