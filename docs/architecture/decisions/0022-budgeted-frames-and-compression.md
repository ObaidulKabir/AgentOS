# 0022 — Context budgets use pinned, required and optional classes; compression touches only data and records its fidelity

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Context OS CX-06 (§3.5), CX-07 (§3.6) |

## Context

Model context windows and budgets are finite. The usual failure is silent truncation: essential inputs are cut off and the agent proceeds as if it had them. The usual remedy, summarization, is lossy and can distort instructions or evidence if it is not controlled.

## Decision

1. Views declare budgets. Entries are packed in three classes:
   - **Pinned**: must be included. If they do not fit at their fidelity floor, resolution **fails** with `Context.BudgetExceeded`. Never silently dropped.
   - **Required**: compressed before they are dropped; if still too large, resolution fails.
   - **Optional**: included by rank until the budget is used; the rest are listed as omitted.
2. Pinned entries are included at `exact` fidelity unless the view declares a lower **fidelity floor** (`extractive`, `abstractive`, `reference`). Pinned content is never degraded below its floor.
3. Compression applies only to **untrusted data**. Instructions (roles, rubrics, templates) are never compressed, rewritten or summarized by the OS.
4. Every compressed entry records its strategy, fidelity class, source and an **expand handle**, so the agent can read more within its budget.
5. Views and contracts may forbid lossy compression for specific entry types.
6. A failed resolution is an explicit, recorded outcome. The agent may request a larger budget (an admitted command), narrow the task or report failure.

## Alternatives considered

- **Truncate to fit.** Cheap and silent; the worst failure mode.
- **Always summarize to fit.** Never fails, but distorts essential inputs without anyone knowing.

## Consequences

- Some steps fail loudly instead of proceeding badly. That is intended.
- Authors should give large input types a size bound or a fidelity floor; the compiler warns when neither exists.
- Fidelity becomes visible in manifests, which lets quality engineering correlate gate failures with compression.
