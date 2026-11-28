# 0006 — Mandatory quality dominates optimization; mandatory gates are independently evaluated

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-07 (§10.3), DM-11 (§9.4), §5.1; Runtime §6.3, §9.2 |

## Context

The charter makes quality an execution invariant (P7) and says cost minimization must not compromise mandatory quality (Charter §10.3). It also calls for independent verification (Charter §4.5). An optimizer that trades quality for cost, or an agent that grades its own work, would undermine both.

## Decision

1. A transition guarded by a mandatory gate (work acceptance, artifact publication, objective satisfaction, memory promotion, execution completion) does not happen until the gate's latest evaluation is `Passed` or `Waived`. `Inconclusive` is never treated as `Passed`.
2. A `Waived` verdict requires an approval from a principal authorized to waive that gate.
3. For a mandatory gate, the evaluator is never the producing agent. Model-based evaluators should not share the producer's context. The required degree of independence (different model family, different provider, human) is set per contract.
4. Gates run in the Quality Engine, which is a separate principal from every agent.
5. **Dominance rule.** No allocation, profile switch or reoptimization may violate a hard constraint or make a mandatory gate infeasible, whatever its objective-function score.
6. The inference gateway does not escalate or degrade models for quality reasons; quality-driven changes are remediation decisions of the Quality Engine.

## Alternatives considered

- **Quality as a weighted term in the objective function.** Flexible, but "mandatory" stops meaning mandatory.
- **Self-evaluation by the producer.** Cheaper, but correlated errors make it weak evidence.

## Consequences

- Evaluation costs money and time; it is charged to the gated work item so the true cost of an outcome is visible.
- Some cheap allocations become ineligible, which may raise cost. That is intended.
- The compiler and deployment must check that independence is satisfiable (AOL §11.3).
