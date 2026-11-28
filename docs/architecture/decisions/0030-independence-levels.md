# 0030 — Evaluation independence has four levels; mandatory model-evaluated criteria default to L2

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-07 (§8.3), §8.4; extends ADR-0006, ADR-0025 |

## Context

ADR-0006 makes evaluator independence configurable per contract but does not define what the configurable levels are. Without defined levels, "independent" means different things in different contracts, and nothing can check it.

## Decision

1. Independence levels:

   | Level | Requirement |
   |---|---|
   | L1 | Different principal from the producer, with isolated context (ADR-0025) |
   | L2 | L1, plus a different **model family** from the producer's offering |
   | L3 | L2, plus a different **provider** |
   | L4 | A **human** evaluator |

2. Mandatory criteria evaluated by models default to **L2**. Contracts may raise it. Lowering a mandatory criterion to L1 must be explicit and is reported as a governance warning.
3. Deterministic evaluators satisfy L1–L3. Only a human satisfies L4.
4. Redundant evaluators in `k-of-n` aggregation must be mutually independent at the criterion's level; otherwise their agreement counts as one vote.
5. In AOL, `independent L2` is equivalent to `independent by modelFamily` (`by provider` for L3, `by human` for L4).

## Alternatives considered

- **L1 as the default.** Cheaper and widens the candidate pool, but producer and evaluator from the same model family share blind spots, which is the failure independence is meant to prevent.
- **L3 as the default.** Stronger, but often infeasible in environments with few providers.

## Consequences

- Environments need offerings from at least two model families for L2 gates to be feasible; deployments check this (ADR-0026).
- Evaluation cost may rise where the cheapest evaluator shares the producer's family.
