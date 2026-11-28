# 0025 — Evaluator context is isolated from the producer and uses faithful copies of the subject

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-11 (§7.4); extends ADR-0006 |

## Context

ADR-0006 requires that mandatory gates are checked by an evaluator independent of the producer, and that model-based evaluators should not share the producer's context. Independence fails in practice if the evaluator sees the producer's reasoning, or judges a model-written summary of the subject instead of the subject itself.

## Decision

1. The Quality Engine resolves evaluator frames from the **evaluator's own views**: the subject artifact, the contract's declared inputs and the rubric.
2. Evaluator frames **must not** include the producer's working memory, scratch or private conversation. They may include the shared space conversation only when the contract explicitly allows it.
3. For mandatory gates, the subject and contract inputs are given at `exact` or `extractive` fidelity. Abstractive derivatives of them are not used unless the contract allows it.
4. The evaluator frame's manifest is retained as evidence and proves what the evaluator saw.

## Alternatives considered

- **Share the producer's frame with the evaluator.** Cheaper, but the evaluator inherits the producer's framing and mistakes.
- **Allow summaries of large subjects by default.** Fits budgets easily, but a model-written summary can carry that model's errors into the check.

## Consequences

- Evaluation of very large subjects may need larger budgets or chunked evaluation; contracts must account for it.
- Independence becomes demonstrable from evidence, not just asserted.
