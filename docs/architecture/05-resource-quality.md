# Agent OS — Intelligent Resource & Quality Architecture

| Field | Value |
|---|---|
| Version | 0.4 (Draft; core decisions locked) |
| Date | 28 November 2026 |
| Status | Draft for architecture review |
| Baseline | [Charter v1.0](00-charter.md), [Domain Model v0.2](01-domain-model.md), [AOL v0.3](02-aol-language.md), [Runtime v0.3](03-runtime.md), [Context OS v0.4](04-context-os.md), [ADRs 0001–0025](decisions/README.md) |
| Roadmap phases | Phase 8 — Intelligence and Resources; Phase 9 — Quality Infrastructure; Phase 10 — Adaptive Control |
| Resolves (proposed) | Charter §17 "Resource Manager" and "Quality Engine"; Domain Model Q7, Q8, Q13; Runtime Q7; Context OS Q2 |

---

## 0. How to Read This Document

### 0.1 Purpose

This document defines how Agent OS decides **what to run with** and **whether the result is good enough**: capability resolution, allocation of models, agents, tools and human reviewers, cost and quality estimation, optimization, budgets in practice, adaptive control, evaluator methodology and calibration, verdict semantics, remediation, human review and evidence.

The two halves belong together. The charter's economic goal is to optimize the **total cost of achieving an outcome** (Charter §14.4), and an outcome only counts when it passes its quality contract. Choosing a cheap model that fails its gate three times is not cheap.

### 0.2 Status markers

**[LOCKED]** restates a charter decision; **[LOCKED — ADR-NNNN]** is locked by that ADR (detail beyond it stays proposed); **[PROPOSED]** is introduced here; **[OPEN]** is listed in §19.

### 0.3 Constraints inherited [LOCKED]

| Source | Constraint |
|---|---|
| Charter §10.3 | Allocatable resources: models and offerings, agent capacity, tools and services, context and storage, compute and network, human review capacity. Optimize quality, cost, latency, throughput and reliability. Cost minimization must not compromise mandatory quality |
| Charter §10.4 | Quality contracts, evaluators, gates, verifiers, evidence, remediation; prefer deterministic checks |
| Charter §10.5 | Federated capability resolution through a Capability Resolution Engine |
| Charter §11 | ModelLattice is authoritative for model intelligence; Agent OS owns selection, allocation, fallback, escalation and execution records |
| ADR-0004 | Allocations, profile switches and verdicts are admitted commands |
| ADR-0006 | Dominance rule; mandatory gates; independent evaluation; waivers need approval; `Inconclusive` is never `Passed` |
| ADR-0007 | Hierarchical, multi-dimensional budgets with reserve/commit |
| ADR-0008 | ModelLattice through an anti-corruption layer with versioned local projections |
| ADR-0014 | Completed calls are never repeated on recovery |
| ADR-0015 | All model and tool calls go through gateways that meter usage |
| ADR-0022 | Compression fidelity is recorded |
| ADR-0025 | Evaluator context is isolated from the producer and uses faithful copies of the subject |

### 0.4 Decisions (summary)

| ID | Decision | Section | Status |
|---|---|---|---|
| RQ-01 | Selection is two-stage: a **feasibility filter** (hard constraints, policy, independence, budget) then **scoring** among feasible candidates only | §3.2 | LOCKED — [ADR-0026](decisions/0026-two-stage-selection-and-allocation-timescales.md) |
| RQ-02 | Allocation happens at three timescales: **deployment** (candidate sets), **assignment** (choice), **step** (transport fallback only) | §3.1 | LOCKED — [ADR-0026](decisions/0026-two-stage-selection-and-allocation-timescales.md) |
| RQ-03 | Cost, latency and quality are estimated as **distributions**, seeded by ModelLattice and updated from execution history | §4 | LOCKED — [ADR-0028](decisions/0028-estimates-and-safe-learning.md) |
| RQ-04 | The optimizer minimizes the **expected cost of an accepted outcome**, including evaluation and remediation, not the cost of a single call | §5.2 | LOCKED — [ADR-0027](decisions/0027-optimize-expected-cost-of-accepted-outcome.md) |
| RQ-05 | The default objective is **lexicographic**: feasibility, then expected cost of accepted outcome, then latency | §5.3 | LOCKED — [ADR-0027](decisions/0027-optimize-expected-cost-of-accepted-outcome.md) |
| RQ-06 | Adaptive changes happen only at **step boundaries**, with hysteresis, and always as admitted commands | §7 | LOCKED — [ADR-0029](decisions/0029-adaptive-changes-at-step-boundaries.md) |
| RQ-07 | Independence of evaluation has defined **levels** (L1–L4); mandatory model-evaluated criteria default to **L2** (different model family) | §8.3 | LOCKED — [ADR-0030](decisions/0030-independence-levels.md) |
| RQ-08 | Criteria run **cheapest-first** with short-circuit on mandatory failure | §8.5 | LOCKED — [ADR-0031](decisions/0031-evaluation-order-verdicts-and-calibration.md) |
| RQ-09 | Model-based evaluators carry a **calibration record**; mandatory gates require calibration above a declared threshold | §9 | LOCKED — [ADR-0031](decisions/0031-evaluation-order-verdicts-and-calibration.md) |
| RQ-10 | Remediation feedback to the producer is **structured** and delivered as **untrusted data** | §10.2 | LOCKED — [ADR-0032](decisions/0032-remediation-feedback-as-untrusted-data.md) |
| RQ-11 | Human reviewers and approvers are a **resource pool** with capacity, queues and SLAs | §11 | LOCKED — [ADR-0034](decisions/0034-human-review-resource-pools.md) |
| RQ-12 | Response caching is off by default, allowed per capability by policy, and **never** used for mandatory-gate evaluation | §13 | LOCKED — [ADR-0033](decisions/0033-response-caching-policy.md) |
| RQ-13 | Performance history is kept per tenant, decays over time, and is never used to rank human principals | §4.4 | LOCKED — [ADR-0028](decisions/0028-estimates-and-safe-learning.md) |

Still proposed as details: exploration policy (§5.4) and reservation sizing (§6.1), which need MVP data.

### 0.5 Revision history

| Version | Changes |
|---|---|
| 0.1 | Initial draft |
| 0.4 | RQ-01 to RQ-13 locked by ADR-0026 to ADR-0034; exploration and reservation sizing stay proposed |
| 0.3 | Review fixes: evaluator-gaming feedback loop countered with audit-corrected learning; evaluator plan recorded with the producer allocation; calibration and success constraints use lower confidence bounds; audit sampling covers both verdicts and feeds invalidation; gold sets hidden from producers; reviewer clearance; independent redundant evaluators; cache key on frame content; provider reliability in attempt cost |
| 0.2 | Self-review fixes: worked example recomputed with stated assumptions; reservations cover attempt plus evaluation, remediation reserves per step; eventual success counts only `Passed` and only within remaining budget; caching never used for remediation attempts; deterministic evaluators satisfy L1–L3 (not L4); option to evaluate all criteria on failure; AOL `independent L2` aligned with `independent by modelFamily` |

---

## 1. Goals and Non-Goals

### 1.1 Goals [PROPOSED]

1. **Cheapest accepted outcome.** Minimize the expected total cost of getting work accepted, under hard constraints and mandatory quality.
2. **Never trade away mandatory quality.** Feasibility is decided before scoring (ADR-0006).
3. **Explainable decisions.** Every allocation and every verdict records its inputs, candidates, estimates and reasons.
4. **Trustworthy evaluation.** Automated checks are calibrated against ground truth and monitored for drift.
5. **Learn safely.** Estimates improve from history without runaway feedback loops or cross-tenant leakage.
6. **Cheap on the hot path.** Expensive analysis (ModelLattice queries, candidate ranking) happens ahead of time.

### 1.2 Non-goals [PROPOSED]

- Choosing models outside the candidates ModelLattice and the environment allow.
- Guaranteeing a quality outcome. The system guarantees that **unaccepted** outcomes never pass as accepted.
- Pricing or billing customers. Cost here means the cost Agent OS incurs and attributes; billing is a separate product concern.

---

## 2. Capability Resolution

### 2.1 Capability Resolution Engine [PROPOSED]

The engine turns a `CapabilityRequirement` (Domain Model §4.4) into a set of **candidate providers**: agents, model offerings, tools and external services.

| Source (Charter §10.5) | Provides |
|---|---|
| Native Agent Registry | Agent definitions in the tenant's registry |
| External agent registries | Agents from trusted third-party registries |
| ModelLattice (via adapter, ADR-0008) | Model offerings with capability, cost and performance intelligence |
| MCP servers | Tools exposed as capabilities (through generated declarations, ADR-0012) |
| Tool registries | HTTP/OpenAPI and native tools |
| Enterprise registries | Internal services with their own catalogs |

### 2.2 Rules [PROPOSED]

- Only registries **enabled for the environment** are consulted. Each registry has a trust level that policy can use, for example "external agents may not handle `confidential` labels".
- A candidate is returned only with a **conformance proof**: its declared input and output types match the requirement (nominal types, ADR-0012) and its effect class is at most what the requirement allows.
- Resolution results are cached with the registry versions they came from. Allocations record those versions.

---

## 3. Allocation

### 3.1 Three timescales (RQ-02) [LOCKED — ADR-0026]

| When | Decides | Data used | Cost |
|---|---|---|---|
| **Deployment** | **Candidate sets** per requirement: the feasible offerings, providers and profiles for each agent and capability in this environment | ModelLattice projections, environment providers, policies, residency, independence rules | Seconds to minutes, once per deployment and on relevant changes |
| **Assignment** | **The choice** for one work item: agent, profile, offering, tool providers, reservation size | Candidate set, current estimates, remaining budget, queue state, objective function | Milliseconds |
| **Step** | Transport **fallback** only, along the binding's fallback chain (Runtime §9.2) | Provider health | Microseconds |

ModelLattice is queried at deployment time and when projections change, never on the step hot path (ADR-0008). Quality-driven changes of model or profile are **not** step-time decisions; they come from remediation (§10) or adaptive control (§7) at step boundaries.

### 3.2 Two-stage selection (RQ-01) [LOCKED — ADR-0006, ADR-0026]

```mermaid
flowchart LR
    R[Requirement] --> C[Candidate set]
    C --> F{Feasibility filter}
    F -- infeasible --> X[Excluded with reason]
    F -- feasible --> S[Score by objective function]
    S --> A[Allocation record]
```

**Feasibility filter** (all must hold):

- capability conformance (§2.2),
- hard constraints (residency, provider allow/deny, data labels, effect classes),
- policies at every scope,
- independence requirements of every mandatory gate the work feeds (§8.3), for example the producer's offering must differ in model family from the planned evaluator's,
- remaining budget can cover the reservation (§6.1),
- provider health and quota.

Because independence depends on both sides, the producer's allocation records an **evaluator plan**: the evaluator candidates that satisfy each gate's independence level against the chosen producer. At evaluation time the Quality Engine chooses from that plan, re-checking health and budget. If none is available by then, the criterion is `Inconclusive` and follows its escalation path (§8.6). The independence level is never lowered silently.

**Scoring** happens only among feasible candidates. A candidate excluded by the filter can never win on score. This makes the dominance rule of ADR-0006 true by construction.

If no candidate is feasible, the result is an explicit `Allocation.Infeasible` event with reasons. Policy decides what follows: request approval to relax a soft constraint, request a larger budget, or fail the work item.

### 3.3 Allocation record [PROPOSED]

Extends Domain Model §9.4. Every allocation records: requirement; candidate set version; excluded candidates with reasons; scores of feasible candidates; chosen agent, profile, offering and providers; estimates used (with model versions); ModelLattice projection versions; reservation; objective function and its version. Reallocation creates a new record that references the previous one.

---

## 4. Estimation (RQ-03) [LOCKED — ADR-0028]

### 4.1 What is estimated [PROPOSED]

For each combination of **(capability or agent profile, offering, artifact type)**:

| Quantity | Unit | Used for |
|---|---|---|
| Input tokens | tokens | Cost; mostly known after context resolution |
| Output tokens | tokens | Cost; uncertain |
| Steps per assignment | count | Cost and latency for agents |
| Tool calls per assignment | count, per tool | Cost |
| Latency | seconds | Scheduling, SLOs |
| **First-pass acceptance probability** `p` | probability | Expected cost of accepted outcome (§5.2) |
| Remediation success probability per step | probability | Expected cost of accepted outcome |
| Human review time | minutes | Human pool capacity and cost |

### 4.2 Distributions, not points [PROPOSED]

Estimates are distributions (at minimum a mean and an upper percentile, typically p50 and p90) with a sample count. Point estimates hide risk: a model that is cheap on average but occasionally produces very long outputs needs a larger reservation.

### 4.3 Priors and learning [PROPOSED]

- **Cold start:** priors come from ModelLattice cost and performance intelligence (projected, ADR-0008) and from capability cost profiles (AOL §4.4).
- **Learning:** every completed assignment, evaluation and remediation updates the estimates for its combination. Updates shrink toward the prior when samples are few, so a handful of lucky runs cannot dominate.
- **Decay:** older observations lose weight over time, because providers update models and prices.
- **Change detection:** a ModelLattice projection update for an offering (new version, new price) resets or widens that offering's estimates.
- The estimation method itself is pluggable behind an `Estimator` contract. Specific algorithms are [OPEN] (§19, Q1).

### 4.4 History and reputation (RQ-13, resolves Domain Model Q13) [LOCKED — ADR-0028]

Execution history is the data behind estimates: first-pass gate rates, costs, latencies and remediation outcomes per combination. Safeguards:

- **Per tenant.** History is kept and used within a tenant. Cross-tenant learning happens only through ModelLattice's own intelligence or by explicit tenant opt-in [OPEN] (§19, Q2).
- **Exploration floor.** A feasible candidate is never starved of data entirely; a small, policy-bounded share of assignments may go to under-sampled candidates (§5.4).
- **Decay** (above), so early bad luck is forgotten.
- **Evaluator gaming.** First-pass rates are learned from gate verdicts, so over time the optimizer would favour producers that are good at passing a particular evaluator rather than at the task. To counter this, `p` is corrected with human audit results where available (§9.2); audit disagreement is tracked per producer–evaluator combination; and a combination whose audited disagreement exceeds the evaluator's calibration is flagged and excluded from learning until reviewed. L2 independence (§8.3) reduces shared blind spots in the first place.
- **No ranking of people.** Human reviewer and approver performance is used for capacity planning only (queue times, throughput), never to score, rank or route people by quality. Any such use would need its own ADR and legal review.

---

## 5. Optimization

### 5.1 Objective dimensions [LOCKED list — Charter §10.3]

Outcome quality, cost, latency, throughput, reliability.

### 5.2 Expected cost of an accepted outcome (RQ-04) [LOCKED — ADR-0027]

For a candidate allocation `c` of a gated work item:

```
E[Cost(c)] = A(c)                          expected attempt cost (model, tools, steps)
           + V                             expected evaluation cost for the gate
           + (1 − p(c)) · R(c)             expected remediation cost if the first attempt fails
```

where `R(c)` is the expected cost of walking the remediation policy (§10) from a failure, including further attempts, evaluations and escalations, weighted by the probability of each step being reached. `p(c)` is the estimated first-pass acceptance probability.

Consequences:

- A model with half the attempt cost but a much lower `p` can be **more** expensive overall. The optimizer sees this directly.
- The probability of **eventual** acceptance within the remediation limits is also computed. Only `Passed` counts as success; a `Waived` outcome does not. Remediation paths that would exceed the remaining budget count as failures. Objectives MAY declare a minimum (`success >= 95%`), which then becomes a feasibility constraint. Because `p` and the remediation probabilities are estimates, the constraint is checked against a **lower confidence bound** (default 80% confidence, set by policy). If no candidate meets the bound but some meet it on the point estimate, the constraint accepts the best of those and marks the allocation `feasible-under-uncertainty`, so the decision is visible and its outcome feeds learning.
- For work without a gate, `V = 0` and `p = 1`, and the formula reduces to the attempt cost.
- `A(c)` includes expected transport retries and fallback calls derived from the provider's reliability estimate. This is how reliability (Charter §10.3) enters the cost.
- The same structure gives **expected latency to acceptance**.

### 5.3 Objective functions (RQ-05) [LOCKED — ADR-0027]

| Form | Meaning | Default for |
|---|---|---|
| **Lexicographic** (default) | Among feasible candidates, minimize expected cost of accepted outcome; break near-ties (within a tolerance) by expected latency to acceptance, then by reliability | All work unless declared otherwise |
| **Weighted** | Minimize a weighted sum of normalized expected cost, latency and failure probability | Applications that declare explicit trade-offs |
| **Deadline-first** | Minimize the probability of missing the deadline, then cost | Work with tight deadlines (`optimize deadline-first`) |

Quality is not a scored term in any form: it is either a feasibility constraint (mandatory gates, minimum success probability) or it enters through `p` and `R`, which turn quality into cost. This keeps "mandatory" meaning mandatory (ADR-0006).

### 5.4 Exploration [PROPOSED]

To keep estimates honest, the optimizer may occasionally choose a feasible candidate that is not the best-scoring one. Rules:

- Only feasible candidates, only within a tenant-level **exploration budget** (for example at most 5% of assignments and a money cap per month).
- Never for work with `irreversible` external effects or for evaluators of mandatory gates.
- Disabled entirely by policy where reproducibility matters more than learning.
- Exploration choices are marked in their allocation records.

---

## 6. Budgets in Practice

Builds on ADR-0007.

### 6.1 Reservation sizing [PROPOSED]

An assignment's reservation is the **p90 of the cost distribution of its first attempt plus its evaluation**, capped by the work item budget. Using an upper percentile, not the mean, means most attempts finish within their reservation; the unused part is released at commit. Each remediation step reserves its own budget when it starts, so budget is not locked for remediation that may never be needed. Remediation still shapes the choice: the expected cost of accepted outcome (§5.2) and the eventual success probability already account for it.

### 6.2 Threshold and limit responses [PROPOSED]

| Event | Default response (overridable by policy or AOL reactions) |
|---|---|
| Soft threshold reached (`BudgetThresholdReached`) | Reoptimize remaining work: prefer cheaper feasible candidates and profiles; reduce exploration to zero |
| Reservation would exceed remaining budget | Try a cheaper feasible allocation; else request approval for more budget; else fail the work item |
| Hard limit reached mid-step | Gateway stops the call (Runtime §9.2); step ends as `budget-exhausted`; remediation or approval per policy |

### 6.3 Degradation strategies [PROPOSED]

When budget is short, the optimizer may only use strategies that keep every mandatory gate feasible: cheaper profiles, tighter context budgets for optional entries, fewer competitors in competitive work, deferring advisory criteria. It may never drop a mandatory gate, lower a declared fidelity floor or skip a required approval.

---

## 7. Adaptive Control (RQ-06) [LOCKED — ADR-0029]

### 7.1 Triggers [PROPOSED]

Budget thresholds, SLO breaches, rising gate failure rates for a combination, provider incidents or price changes, queue build-up in a resource pool, and invalidation events (ADR-0024).

### 7.2 Rules [PROPOSED]

- Adaptive changes are **commands** (`SwitchAgentProfile`, `Allocate`, `Reoptimize`) and pass admission (ADR-0004).
- They take effect only at **step boundaries**, never mid-step.
- **Hysteresis**: a change needs the trigger to persist past a threshold and a minimum interval since the last change for the same work, to prevent flapping between profiles.
- Every adaptive change records the trigger, the previous and new allocation, and the expected effect, so its benefit can be measured afterwards.

---

## 8. Quality Model

### 8.1 From contract to verdict [PROPOSED]

```
QualityContract ─ criteria[] ─ each: Evaluator, threshold, mandatory|advisory, weight
QualityGate     ─ binds a contract to a lifecycle transition
Evaluation      ─ one run of a gate on one subject → criterion results → verdict + evidence
```

### 8.2 Criterion results [PROPOSED]

Each criterion produces a **result**: a score or a boolean, a **confidence** (for model and composite evaluators), a pass/fail/inconclusive outcome against its threshold, a rationale, and evidence references.

- A result is `Inconclusive` when the evaluator's confidence is below the criterion's confidence threshold, when the evaluator errored, or when required inputs were missing.
- `Inconclusive` is never treated as `Passed` (ADR-0006).

### 8.3 Independence levels (RQ-07) [LOCKED — ADR-0030]

ADR-0006 makes independence configurable per contract. This document defines the levels:

| Level | Requirement |
|---|---|
| **L1** | Evaluator is a different principal from the producer, with isolated context (ADR-0025) |
| **L2** | L1, plus a different **model family** from the producer's offering |
| **L3** | L2, plus a different **provider** |
| **L4** | A **human** evaluator |

- Mandatory criteria evaluated by models default to **L2**. Contracts may raise the level; lowering a mandatory criterion to L1 must be explicit and is reported as a governance warning.
- Deterministic evaluators satisfy L1–L3, because they do not share a model's failure modes. Only a human satisfies L4. They still run in a separate sandbox (Runtime §8.6).
- Levels feed the feasibility filter (§3.2): the producer's and evaluator's allocations are chosen together so the required level is achievable.

### 8.4 Aggregation [PROPOSED]

| Rule | Verdict |
|---|---|
| `all-mandatory` (default) | `Passed` if every mandatory criterion passed; `Failed` if any failed; otherwise `Inconclusive` |
| `weighted ≥ x` | Mandatory criteria must pass; then the weighted score of all criteria must reach `x` |
| `k-of-n` | For composite or redundant evaluators: at least `k` of `n` evaluators agree. The `n` evaluators must be mutually independent at the criterion's level; otherwise their agreement counts as one vote |

Advisory criteria never change the verdict; they are recorded and reported.

### 8.5 Evaluation order and short-circuit (RQ-08) [LOCKED — ADR-0031]

Criteria run **cheapest-first**: deterministic checks, then model-based, then human. If a mandatory criterion fails, remaining mandatory criteria are skipped and the verdict is `Failed` with the failing criterion's evidence. Advisory criteria are run only when the mandatory ones pass, unless the contract asks for full reports. Expensive evaluations are therefore spent only on outputs that already pass the cheap checks.

The trade-off is that revision feedback then lists only the first failure, and the next version may fail a criterion that was never run. Contracts where revisions are expensive may set `evaluate all on failure` to give complete feedback in one round.

### 8.6 Inconclusive handling [PROPOSED]

An `Inconclusive` criterion is escalated along the contract's declared path, by default: retry the evaluator once, then a second evaluator at the next independence level, then a human. Each escalation is a separate, metered evaluation with its own evidence.

---

## 9. Evaluator Trust and Calibration (RQ-09, resolves Domain Model Q8) [LOCKED — ADR-0031]

### 9.1 Calibration record [PROPOSED]

Every model-based or composite evaluator used for a criterion has a **calibration record** per (criterion, artifact type, evaluator version):

| Measure | Meaning |
|---|---|
| Agreement with ground truth | Rate at which the evaluator's pass/fail matches gold labels or expert human judgments |
| Failure recall | Share of truly bad outputs it fails (missed failures are the dangerous error) |
| Failure precision | Share of its failures that are truly bad (false failures cost remediation money) |
| Confidence calibration | Whether its stated confidence matches observed accuracy |
| Sample size and date | How much evidence the record is based on, and how recent |

### 9.2 Where ground truth comes from [PROPOSED]

- **Gold sets** shipped with contracts (fixtures, as in AOL `test` declarations) and maintained by application teams. Gold sets and audit labels are **excluded from producer context**: no producer view can include them, so producing agents cannot learn the test.
- **Sampled human audit**: a policy-set fraction of automated verdicts on mandatory gates is reviewed by humans from the review pool (§11). Sampling is random and stratified: it covers both `Passed` verdicts (to find missed failures) and `Failed` verdicts (to find false failures), and oversamples verdicts close to the threshold. Producers cannot know which outputs will be audited. When an audit finds that an accepted output is actually bad, `Audit.Disagreed` is emitted and the artifact is handled by its invalidation policy (ADR-0024).
- **Downstream signals**: later invalidations, human rejections of accepted work, and incident reports, used as weaker evidence.

### 9.3 Rules [PROPOSED]

- A mandatory criterion declares minimum calibration, for example `failure recall >= 0.95 over >= 200 samples`. The threshold is checked against the **lower confidence bound** of the measured value (default 95% confidence), not the observed rate, so a small or lucky sample does not qualify an evaluator. An evaluator below the minimum cannot be the sole evaluator for that criterion; the contract's fallback (composite with a second evaluator, or human) is used instead.
- **Drift monitoring:** if audited agreement drops below the threshold, the evaluator is flagged, the deployment is notified, and policy decides whether to switch to the fallback automatically.
- Changing an evaluator's model or rubric creates a new evaluator version with a fresh calibration record. Earlier calibration does not carry over automatically.

### 9.4 Compression fidelity (resolves Context OS Q2, proposed) [PROPOSED]

Abstractive derivatives (Context OS §3.6) are evaluated the same way: a faithfulness evaluator measures sampled summaries against their sources, giving each compressor a fidelity record. Views and contracts can require a minimum compressor fidelity before abstractive compression is allowed for gated work. Mandatory-gate subjects are already protected by ADR-0025.

---

## 10. Remediation

### 10.1 Bounded state machine [PROPOSED]

The remediation policy (Domain Model §10.5, AOL `remediate { … }`) is an ordered list of steps with attempt limits. On each failed or inconclusive verdict the Quality Engine moves to the next applicable step:

| Step | Effect | Notes |
|---|---|---|
| `revise` | Same producer receives structured feedback and produces a new version | Default first step |
| `retry` | Same producer, fresh attempt without feedback | For transient or format failures |
| `escalate model` | Producer switched to a higher profile or model tier | Allocated through the feasibility filter |
| `reassign` | Different agent | New assignment |
| `request human review` | Human evaluator decides | Uses the review pool |
| `request waiver` | Approval to accept despite failure | ADR-0006; recorded with evidence |
| `fail` | Work item `Failed` | Terminal (Domain Model §5.2) |

Each step reserves its own budget (§6.1). If the remediation budget runs out, the next step is `fail` unless policy routes to approval. The expected cost of the whole path is what `R(c)` estimates (§5.2).

### 10.2 Structured feedback as untrusted data (RQ-10) [LOCKED — ADR-0032]

Feedback for `revise` contains the failed criteria, their thresholds and scores, short evidence excerpts (for example the uncited sentences), and the evaluator's rationale. It is delivered to the producer as a **delimited, untrusted data segment** in its next frame (ADR-0013), not as an instruction. Evaluator output is derived from the producer's own (untrusted) content, so treating it as an instruction would let content that passed through the evaluator steer the producer. The trusted part of a revision request is a fixed OS instruction ("revise to satisfy the failed criteria below").

---

## 11. Human Review and Approval as Resources (RQ-11) [LOCKED — ADR-0034]

- **Pools:** reviewers and approvers are organized into resource pools (Domain Model §8.4) bound to roles (`requires role editor`, AOL §4.7), with capacity, working hours and SLAs.
- **Queues:** human tasks (reviews, approvals, waivers, uncertain-outcome reconciliations from Runtime §10.4) are scheduled like other work, with priority and deadlines.
- **Budget:** review time is a budget dimension (ADR-0007), with a cost per minute that is configured per pool.
- **Context:** a human task presents the subject, the evidence and the criterion, built through the Context Service under the reviewer's own permissions. Only reviewers whose permissions cover the subject's labels are eligible for a task. If none is available, the task waits or escalates by policy; it is never shown to an uncleared reviewer.
- **Timeouts:** an unanswered task follows its policy (escalate to another approver, default-deny, or fail). It never defaults to approval.

How human tasks appear to people (inbox, notifications, Studio) belongs to the Developer Experience design (Runtime Q9).

---

## 12. Evidence and Cost of Quality

- **Evidence** (Domain Model §10.4) includes criterion results, evaluator frame manifests (ADR-0025), test logs, reviewer notes and the exact subject version. It is immutable and retained per the contract.
- **Cost of quality** is reported separately from production cost: evaluation, remediation, human review and audit sampling, per gate, application and tenant. It answers "what does our quality bar cost us, and where?"
- **Quality reports** per contract: first-pass acceptance rate, remediation step distribution, waiver rate, evaluator calibration status, audit disagreement rate.

---

## 13. Response Caching (RQ-12, resolves Runtime Q7) [LOCKED — ADR-0033]

| Rule | Detail |
|---|---|
| Default | Off |
| Enabling | Per capability, by policy, for calls whose purpose tolerates reuse (embeddings, classification, extraction with deterministic settings) |
| Cache key | Allocation (offering and settings) + hash of the assembled frame content (entries with versions and hashes, excluding snapshot identifiers) + capability version |
| Never | Evaluations for mandatory gates; calls with external side effects; producer calls during remediation (`revise`, `retry`, `escalate`), because a revision must be a fresh attempt and a cached call would return the same failing output |
| Recording | Cache hits are journaled (ADR-0014) and visible in the Explain API and cost reports |
| Scope | Per tenant only |

Provider-side prefix caching (Context OS CX-12) is not response caching: it does not change model outputs and is allowed everywhere.

---

## 14. ModelLattice Integration Details

Builds on ADR-0008.

- **Adapter operations:** search offerings by capability requirement; fetch offering details (capabilities, pricing, limits, regions, performance); subscribe to changes. Over REST for bulk sync, MCP for exploratory queries from tooling.
- **Projection sync:** the control plane syncs projections for offerings used by any active deployment, plus candidates in their candidate sets, and pushes changes to execution planes (Runtime §12.2).
- **Change handling:** a price or version change updates candidate sets at the next deployment refresh and widens affected estimates (§4.3). An offering removed by ModelLattice is removed from candidate sets; active assignments finish on it if the provider still serves it.
- **Failure:** if ModelLattice is unavailable, allocation continues on cached projections and candidate sets; new deployments that need fresh resolution wait.

---

## 15. AOL Surface

Illustrative additions, consistent with AOL v0.3.

```aol
application MarketBrief {
  optimize {
    objective lexicographic          // default; or weighted { cost 0.6, latency 0.4 } or deadline-first
    success >= 95%                   // minimum probability of eventual acceptance (feasibility)
    explore off                      // disable exploration for this application
  }
  …
}

contract BriefAcceptance(findings: ResearchFindings) for Brief {
  require CitationCoverage(subject, findings) == 1.0
  require Consistency(subject, findings) >= 0.8
    independent L2
    calibrated failureRecall >= 0.95 over 200 samples
    fallback human editor
    inconclusive below confidence 0.7
  advise Readability(subject) >= 0.6

  audit 5% by editor
  remediate { revise max 2; escalate model max 1; request waiver from editor; fail }
}
```

`independent L2` is equivalent to AOL's `independent by modelFamily` (L3: `by provider`, L4: `by human`). The compiler checks that independence levels are achievable from the declared model requirements, that `fallback` roles are declared with `requires role`, and that audit percentages and calibration thresholds are well-formed.

---

## 16. Events and Commands

Additions to Domain Model §13.

| Commands | Events |
|---|---|
| `RefreshCandidateSets`, `Reoptimize`, `RecordCalibrationSample`, `FlagEvaluator`, `RequestHumanReview` | `CandidateSet.Updated`, `Allocation.Infeasible`, `Allocation.Explored`, `Estimate.Updated`, `Evaluator.CalibrationChanged`, `Evaluator.Flagged`, `Audit.Disagreed`, `Remediation.StepStarted`, `Remediation.Exhausted` |

---

## 17. MVP Subset

Aligned with the other MVP subsets:

- Capability resolution from the native registry, ModelLattice and MCP tools.
- Candidate sets at deployment; choice at assignment; transport fallback at step.
- Two-stage selection; allocation records.
- Estimates as p50/p90 with ModelLattice priors and simple shrinkage updates; per-tenant history; no exploration.
- Lexicographic objective with expected cost of accepted outcome.
- p90 reservations; threshold-triggered profile switching with hysteresis.
- Deterministic and model evaluators; independence L1 and L2; `all-mandatory` aggregation; cheapest-first with short-circuit; inconclusive retry once, then fail.
- Remediation steps `revise`, `retry`, `escalate model`, `fail`; structured feedback as untrusted data.
- Calibration records from gold sets only (no human audit yet).
- Response caching off.
- Cost-of-quality reporting.
- Deferred: human evaluators and review pools, waivers, audit sampling, L3/L4, weighted and deadline-first objectives, exploration, external agent registries.

---

## 18. Worked Example: Choosing the Writer's Model

The Market Brief Writer needs long context; its contract requires consistency ≥ 0.8 at L2.

1. **Deployment.** The environment offers three long-context offerings for Writer: *A* (advanced tier), *B* (standard tier) and *C* (advanced tier). Every evaluator offering available for `Consistency` in this environment is in *C*'s model family, so L2 cannot be met with *C*; it is excluded from the candidate set with that reason.
2. **Estimates.** Assumptions: each evaluation costs $0.10; a revision costs 60% of a first attempt; the contract's remediation is `revise max 2`, then `escalate model` (B escalates to A's tier; A escalates to a premium tier at $2.00 with `p` = 0.95); waivers do not count as success.

   | Offering | Attempt cost | `p` (first pass) | Revise success | Expected cost of accepted outcome | Eventual success |
   |---|---|---|---|---|---|
   | A | $0.80 | 0.85 | 0.70 | **$1.04** | 99.9% |
   | B | $0.35 | 0.30 | 0.35 | **$1.07** | 95.6% |

   For A: 0.90 (attempt + evaluation) + 0.15 × 0.58 (first revise) + 0.045 × 0.58 (second revise) + 0.0135 × 2.10 (escalation) ≈ $1.04. For B: 0.45 + 0.70 × 0.31 + 0.455 × 0.31 + 0.296 × 0.90 ≈ $1.07.
3. **Selection.** The application declares `success >= 95%`, so both are feasible. B costs less than half as much per call, but its low first-pass rate makes its expected cost of an accepted outcome higher, and its expected latency to acceptance is roughly double because most runs need revisions. A is chosen. A per-call optimizer would have chosen B.
4. **Reservation.** p90 of A's first attempt cost ($1.10) plus evaluation ($0.10): $1.20, reserved against the work item budget. Remediation steps reserve their own budget if they happen.
5. **Evaluation.** Citation coverage (deterministic, cheap) passes; consistency (model, L2) scores 0.71 → mandatory failure → short-circuit, readability not run.
6. **Remediation.** `revise`: structured feedback lists the unsupported sentences as untrusted data; version 2 passes.
7. **Learning.** History for (Writer/default, A, Brief) records one failure and one successful revise; estimates update with shrinkage.
8. **Budget threshold.** The execution reaches 80% of budget; adaptive control waits for the next step boundary and switches to `Writer/fast` only if a feasible candidate under `fast` still meets `success >= 95%`; otherwise it records that no cheaper feasible option exists.

---

## 19. Open Questions

| # | Question | Resolve in |
|---|---|---|
| Q1 | Estimation algorithms (Bayesian updating, quantile regression, bandits) and how to evaluate them offline | Resource & Quality v0.2, using MVP data |
| Q2 | Cross-tenant learning by opt-in: privacy model, aggregation, value | Product and legal decision |
| Q3 | Exact exploration policy and how to measure its cost against its benefit | After MVP |
| Q4 | Default calibration thresholds per criterion type; minimum gold-set sizes | Quality engineering guideline |
| Q5 | Pricing of human review time and how review cost is shown to application owners | Developer Experience / product |
| Q6 | Fairness and legal limits on any use of human performance data | Legal review (any change to RQ-13 needs an ADR) |
| Q7 | Joint optimization across many work items of one objective (instead of per assignment) | Resource & Quality v0.2 |
| Q8 | Optimization of competitive work (how many competitors, when to stop early) | Resource & Quality v0.2 |
| Q9 | Evaluating open-ended creative outputs where gold labels are weak | Quality engineering research |
| Q10 | Billing integration: mapping attributed cost to customer charges | Product / commercial design |
| Q11 | Real provider adapters behind `IInferenceGateway`. First one resolved 2026-12-16: OpenAI-compatible, covering OpenAI and OpenRouter (545 of ModelLattice's 581 offerings). Open: a second adapter (native Anthropic or Gemini), the fallback chain, and metering tokens and cost back to the Resource Manager and to ModelLattice's `feedback` endpoint | W4, milestone M5; DevWeave `AOS-ARCH-PROVIDER-ADAPTER`; see [03-runtime.md §9.2, §16](03-runtime.md) |

---

## 20. Traceability

| Requirement | Where addressed |
|---|---|
| Charter §10.3 Allocatable resources | §2, §3, §11 |
| Charter §10.3 Quality, cost, latency, throughput, reliability | §5 |
| Charter §10.3 Cost never compromises mandatory quality | §3.2, §5.3, §6.3 |
| Charter §10.4 Contracts, evaluators, gates, verifiers, evidence, remediation | §8–§12 |
| Charter §10.4 Prefer deterministic checks | §8.3, §8.5 |
| Charter §10.5 Capability Resolution Engine | §2 |
| Charter §11.2 Selection, fallback, escalation, execution records | §3, §10.1, §14 |
| Charter §14.1 Adaptive applications | §7 |
| Charter §14.4 Total cost of outcome | §5.2, §12 |
| Charter §14.5 Continuous quality governance | §9.2, §9.3, §12 |
| ADR-0006 Dominance, independence, waivers, inconclusive | §3.2, §8.2–§8.6, §10.1 |
| ADR-0007 Reserve/commit budgets | §6 |
| ADR-0008 ModelLattice adapter and projections | §3.1, §14 |
| ADR-0013 Untrusted data | §10.2 |
| ADR-0025 Evaluator context | §8.3, §9.4 |
| Domain Model Q7 Optimization algorithms and learned estimates | §4, §5 (algorithms remain open, Q1) |
| Domain Model Q8 Evaluator calibration and independence levels | §8.3, §9 |
| Domain Model Q13 Reputation and feedback loops | §4.4 |
| Runtime Q7 Response caching | §13 |
| Context OS Q2 Summarization fidelity | §9.4 |
