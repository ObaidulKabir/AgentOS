# 0007 — Hierarchical, multi-dimensional budgets with reserve/commit accounting

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Domain Model DM-08 (§8.5); Runtime §4.1 stage 8, §4.3, §6.2, §9.2 |

## Context

Money, time and model usage are resources (P6). Many agents spend concurrently against the same limits, and costs are only known after a call completes. Checking "spent so far" before each call lets concurrent work overshoot a limit.

## Decision

1. Budgets form a tree: tenant, deployment, execution, objective, work item, assignment. A child's limits must fit in its parent's remaining capacity when created.
2. A budget can limit several dimensions: money (per currency), tokens, model calls, tool calls, wall time, compute time, human review minutes.
3. Spending is **reserve → commit/release**. An estimate is reserved before work starts; actual usage is committed afterwards and the difference released.
4. Soft thresholds emit `BudgetThresholdReached`. Hard limits make further reservations fail; what happens then (suspend, degrade, request approval, fail) is set by policy.
5. Shared budgets above one execution are spent through leased allowances held by kernel nodes, so admission stays local while overspend is bounded by one slice per node.
6. Usage is metered at the gateways, where it actually happens.

## Alternatives considered

- **Post-hoc accounting only.** Simple, but limits become reports instead of controls.
- **Global synchronous budget service on every call.** Exact, but a single bottleneck and failure point on the hot path.

## Consequences

- Cost estimation quality matters: poor estimates cause premature limit hits or many release adjustments. Estimation is part of the Resource & Quality Architecture.
- A small, bounded overspend of shared budgets is possible by design (one allowance slice per node).
