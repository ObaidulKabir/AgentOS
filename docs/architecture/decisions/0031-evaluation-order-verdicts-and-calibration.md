# 0031 — Evaluation order, verdict semantics and evaluator calibration

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-08 (§8.2, §8.4–§8.6), RQ-09 (§9); resolves Domain Model Q8; Context OS Q2 (§9.4) |

## Context

The charter prefers deterministic checks and requires independent verification (Charter §10.4). Model-based evaluators are themselves fallible: without measured accuracy, a mandatory gate is only as trustworthy as an unmeasured judge. Evaluation also costs money, and running every criterion on every output wastes it.

## Decision

**Evaluation order and verdicts**

1. Criteria run **cheapest-first** (deterministic, then model, then human). A failed mandatory criterion short-circuits the rest unless the contract sets `evaluate all on failure`.
2. Each criterion result carries an outcome, a score, a confidence (for model and composite evaluators), a rationale and evidence. A result is `Inconclusive` when confidence is below the criterion's threshold, the evaluator errored or inputs were missing.
3. Default aggregation is `all-mandatory`: `Passed` if every mandatory criterion passed, `Failed` if any failed, otherwise `Inconclusive`. Advisory criteria never change the verdict.
4. `Inconclusive` escalates along the contract's path (default: retry once, then a second evaluator at the next independence level, then a human). It is never treated as `Passed` (ADR-0006).

**Calibration**

5. Every model-based or composite evaluator has a **calibration record** per (criterion, artifact type, evaluator version): agreement with ground truth, failure recall, failure precision, confidence calibration, sample size and date.
6. Mandatory criteria declare minimum calibration. Thresholds are checked against the **lower confidence bound** of the measured value (default 95% confidence). An evaluator below the minimum cannot be the sole evaluator; the contract's fallback is used.
7. Ground truth comes from **gold sets** and **sampled human audit**. Audit sampling is random and stratified across `Passed` and `Failed` verdicts, oversamples verdicts near the threshold, and is unpredictable to producers. An audit that finds an accepted output bad emits `Audit.Disagreed` and triggers the artifact's invalidation policy (ADR-0024).
8. Gold sets and audit labels are **excluded from producer context**.
9. Changing an evaluator's model or rubric creates a new evaluator version with a fresh calibration record. Drift below threshold flags the evaluator.
10. Compressors used for abstractive context are calibrated the same way for faithfulness.

## Alternatives considered

- **Trust model evaluators without measurement.** Cheap, but gates become unverifiable.
- **Audit only passed verdicts.** Finds missed failures but not false failures, which waste remediation money.
- **Point-estimate thresholds.** Small or lucky samples qualify weak evaluators.

## Consequences

- Mandatory gates with model evaluators need gold sets before they can rely on those evaluators alone.
- Human audit capacity becomes a standing cost of trustworthy automation (ADR-0034).
