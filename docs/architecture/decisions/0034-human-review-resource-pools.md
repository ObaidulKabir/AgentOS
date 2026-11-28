# 0034 — Human reviewers and approvers are governed resource pools

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-11 (§11); Charter §10.3 (human review capacity) |

## Context

The charter lists human review capacity as an allocatable resource (Charter §10.3). Reviews, approvals, waivers, audits and uncertain-outcome reconciliations all need people, and people are limited, slow relative to agents, and subject to their own access rights.

## Decision

1. Reviewers and approvers are organized into **resource pools** bound to roles (`requires role …`), with capacity, working hours and SLAs.
2. Human tasks are **scheduled** like other work, with priority and deadlines.
3. Review time is a **budget dimension** (ADR-0007), with a per-pool cost per minute.
4. A human task's context is built under the **reviewer's own permissions**. Only reviewers whose permissions cover the subject's labels are eligible; a task is never shown to an uncleared reviewer.
5. An unanswered task follows its policy (escalate, default-deny or fail). It **never defaults to approval**.
6. Reviewer data is used for capacity planning only (ADR-0028).

How tasks are presented to people (inbox, notifications, Studio) is not part of this decision.

## Alternatives considered

- **Treat humans as an external callback with no capacity model.** Simple, but queues grow unseen and deadlines are missed.
- **Auto-approve on timeout.** Keeps work moving, but turns every approval into a formality.

## Consequences

- Applications that need human gates must have staffed pools in their environment; deployments check that required roles map to principals.
- The cost of human oversight becomes visible in cost-of-quality reports.
