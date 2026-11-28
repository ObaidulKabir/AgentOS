# 0027 — Optimize the expected cost of an accepted outcome, lexicographically, with uncertainty-aware success constraints

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-04 (§5.2), RQ-05 (§5.3); Charter §14.4 |

## Context

The charter's economic goal is the total cost of achieving an outcome, not the cost of individual model calls (Charter §14.4). A cheap model that often fails its gate costs more once evaluation and remediation are counted. Treating quality as a weighted term would make mandatory quality negotiable (ADR-0006).

## Decision

1. The optimizer minimizes the **expected cost of an accepted outcome**: expected attempt cost (including transport retries from provider reliability), plus evaluation cost, plus the probability of first-pass failure times the expected cost of the remediation path.
2. The **probability of eventual acceptance** within the remediation limits is computed alongside. Only `Passed` counts as success; `Waived` does not; paths that would exceed the remaining budget count as failures.
3. A declared minimum (`success >= x%`) is a **feasibility constraint**, checked against a **lower confidence bound** (default 80% confidence, set by policy). If no candidate meets the bound but some meet it on the point estimate, the best of those is accepted and its allocation is marked `feasible-under-uncertainty`.
4. The default objective is **lexicographic**: among feasible candidates, minimize expected cost of accepted outcome; break near-ties by expected latency to acceptance, then reliability. Weighted and deadline-first objectives are available by declaration.
5. Quality is **never a scored term**. It is either a feasibility constraint or it enters as cost through first-pass and remediation probabilities.

## Alternatives considered

- **Minimize per-call cost.** Simple, but systematically prefers models that fail and retry.
- **Hard bound with no uncertainty fallback.** Safer on paper, but new deployments with little data would often have no feasible option.
- **Point estimates for success constraints.** Lets small, lucky samples pass a constraint.

## Consequences

- Allocation quality depends on estimate quality (ADR-0028).
- `feasible-under-uncertainty` decisions are visible and should be monitored; their outcomes feed learning.
