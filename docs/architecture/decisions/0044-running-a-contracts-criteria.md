# 0044 — The quality engine runs a contract's criteria as its own principal: built-in deterministic evaluators bound by the deployment, and calibrated model evaluators at L2

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Built; see Built below |
| Date | 2026-12-17 |
| Affects | Resource & Quality §8 (quality model), §9 (calibration), §10 (remediation), §17 (MVP subset); Runtime §6.3 (Quality Engine), §8.6 (isolation tiers); AOL `contract` and `evaluator` declarations; MVP Definition of Done item 9 |
| Builds on | [ADR-0006](0006-quality-dominance-and-independent-gates.md) (independent gates; `Inconclusive` is never `Passed`), [ADR-0030](0030-independence-levels.md) (L1 and L2), [ADR-0031](0031-evaluation-order-verdicts-and-calibration.md) (order, verdicts, calibration), [ADR-0032](0032-remediation-feedback-as-untrusted-data.md) (feedback as untrusted data), [ADR-0041](0041-artifact-references-and-versions.md) (versions a call reads) |

## Context

A gate today runs one criterion: a hard-coded citation check stands in for every contract. The deployment says so for each gate ("runs only its citation criterion"). Definition of Done item 9 needs a gate with deterministic and model criteria and revise remediation, and the second application needs a different gate to run without code changes.

The rules for a verdict are already decided. Criteria run cheapest first and short-circuit on a mandatory failure; a result carries an outcome, a score, a confidence, a rationale and evidence; the verdict is `all-mandatory`; `Inconclusive` is retried once and then fails; model evaluators need calibration from gold sets before they may decide a mandatory criterion alone (ADR-0031; Resource & Quality §8, §17).

What is not decided is how the runtime runs each kind of evaluator, and three facts block the obvious answers:

- An evaluator `implemented by dotnet` is application code. Running it needs the T1 sandbox (Runtime §8.6), which still waits for its security review.
- Contracts cannot yet declare a minimum calibration or a fallback: the parser rejects `calibrated`, `fallback`, `inconclusive` and `audit`.
- The quality engine is meant to be a separate principal from every agent, which is how independence is enforced (Runtime §6.3). Today the producing agent records the verdict on its own draft.

## Decision

1. **The quality engine is its own principal.** Gate evaluations, their model calls and their verdicts are issued by a system principal for the quality engine, never by the producing agent. Recording a verdict becomes the action `quality.verdict`, granted only to that principal. This also makes every gate at least L1. The engine runs inside the runner at the gate point for now; an event-driven service comes later.
2. **A gate runs when a draft is final.** For a work item with `accept Contract(args)`, every final draft is evaluated before it is published. `subject` is the draft. Each other contract argument is bound from the `accept` arguments, as the artifact version the work item read (ADR-0041).
3. **Criterion form.** A criterion compares one evaluator's score with a constant: `Evaluator(args) <op> number`, with `==`, `!=`, `<`, `<=`, `>`, `>=`. This covers every criterion in the samples. Any other form is reported at deployment, and the criterion's result is `Inconclusive`.
4. **Deterministic evaluators are built-ins bound by the deployment.** Until the T1 sandbox exists, no application code runs as an evaluator. The runtime ships a registry of built-in deterministic evaluators, and a deployment binds each declared evaluator to one by name, the way tools are bound to capabilities. The first built-in is `citation-coverage`: the share of factual sentences that cite a valid finding id, so today's check becomes an ordinary evaluator. An evaluator with no binding is reported at deployment, and its criteria are `Inconclusive`.
5. **Model evaluators run through the inference gateway, at L2.** A `judged by model` evaluator is one model call. Its instruction is the rubric. The subject and the arguments are quoted as untrusted data (ADR-0032). It answers with a score between 0 and 1, a confidence and a rationale, as JSON; an answer that cannot be read is `Inconclusive`. The call is journaled as a model call of the gated work item, charged to its budget (Runtime §6.3). Its offering must meet the evaluator's model requirements and come from a different model family than the call that produced the draft (L2). When either family is unknown, L2 cannot be shown, and the result is `Inconclusive`.
6. **Calibration comes from a deployment file for now.** A model evaluator may decide a mandatory criterion only if it has a calibration record whose agreement lower bound (95%) is at least 0.8. Records are read from a calibration file given to the deployment. Without one, a mandatory model criterion is `Inconclusive` (ADR-0031 rule 6). An advisory model criterion runs without calibration; it is recorded and never changes the verdict. Producing records from gold sets is the next step, not this one.
7. **Order and verdict follow ADR-0031 and the MVP subset.** Deterministic criteria run before model criteria. A failed mandatory criterion stops the rest. Advisory criteria run only after all mandatory ones pass. `Inconclusive` is retried once; if it is still `Inconclusive`, the gate fails. The verdict is `all-mandatory`.
8. **Results and verdicts are recorded.** Each criterion result records its outcome, score, confidence, rationale and evidence, for the draft it judged. The gate verdict for the draft is recorded too. Both are kernel commands issued by the quality engine.
9. **Remediation follows the contract's steps in order.** `revise max N` asks the producer for a new draft and quotes the failed criteria's evidence as untrusted data. `retry` evaluates the same draft again. `escalate model max N` asks for a new draft from the next model tier. `request waiver` is skipped with a deployment warning, since waivers are deferred. `fail` fails the work item and the execution. With no `remediate` block, a failed gate fails at once.

## Alternatives considered

- **Wait for the T1 sandbox before any deterministic evaluator runs.** Safe, but item 9 and the second application would wait on a security review. Built-ins need no sandbox, because they are the runtime's own code.
- **Load the application's .NET evaluator in process.** Rejected: application code would run with the runtime's rights, which Runtime §8.6 forbids.
- **Let an uncalibrated model evaluator decide mandatory criteria in the MVP.** Easier demos, but it reverses ADR-0031 and makes the gate only as good as an unmeasured judge.
- **Keep the producing agent as the recorder.** Rejected: a producer that records its own verdict is not independent at any level.
- **Full CEL criteria over typed artifact fields.** Needs artifacts as typed values; today they are text. Deferred until structured output exists.

## Consequences

- The citation check becomes the `citation-coverage` built-in. Market Brief binds `CitationCoverage` to it, and its other criteria become real: `Consistency` is a model criterion, and `Readability` is advisory and needs a built-in or stays unbound.
- Market Brief's mandatory `Consistency` criterion fails until a calibration record exists for its evaluator. That is the rule of ADR-0031, applied for the first time.
- Every gate costs at least one model call per draft when it has a model criterion, charged to the work item.
- A deployment gains two inputs: evaluator bindings and calibration records.

## Decisions taken on acceptance

The proposed answers to the open questions were accepted: built-in deterministic evaluators bound by the deployment stand in until the T1 sandbox exists; calibration records come from a file now, with gold-set calibration next; an unknown model family makes a model criterion `Inconclusive`; the first built-ins are `citation-coverage`, `max-length` and `contains-all`; the minimum agreement lower bound is 0.8.

## Decided while building

1. **A gated plain draft stays a plain call.** A gated step with no tools, space or split writes its first draft as a plain call, which the engine judges; a draft that does not pass is revised on the turn path. Any gateway can therefore serve a gate's first draft.
2. **An evaluator call that errors is retried like any model call.** The call is journaled before it is sent, so an unanswered call would block the execution from completing. A failed call is recorded and retried on the next run; a call that keeps failing stops the run as a model call that gave up. An answer that cannot be read is still `Inconclusive`.
3. **A model evaluation has its own journal name**, `<item>#gate:<criterion>:<draft>`, and its retries are its turns, so the producer's turns are untouched and a resumed run reuses the evaluator's recorded answer.
4. **The confidence threshold is 0.5** until contracts can declare `inconclusive below confidence`.
5. **A contract's `retry max N` adds N evaluations** of an `Inconclusive` criterion to the one retry every gate gets.
6. **Judges.** A run with model selection chooses judges from its selection catalog plus any offering the quality setup adds; a pinned run uses the setup's offerings.
7. **Criterion names** are the evaluator's name, with `#2` and so on when a contract uses one evaluator twice.
8. **Budget share.** When a deployment splits its money limit into equal reservations, a gate's model evaluations count as calls, since they are charged to the gated work item. Since [ADR-0069](0069-money-left-and-waiting.md), a call reserves less than its share when less is left.
9. **Inputs.** The quality setup is one JSON file with `evaluators`, `calibration` and `offerings`; `aos run --local --quality <file>` reads it, and `--recording <offering>=<file>` gives a judge offering its own recorded answer.
10. **`request human review`** is reported as not run, like `escalate model`.

## Built

- **Kernel.** Recording criterion results and gate verdicts is the action `quality.verdict`, granted only to the quality engine's principal, `aos-quality`. A criterion result records its outcome, whether the criterion is mandatory, its score, the evaluator's confidence, a rationale and evidence, once per draft and criterion. A gate verdict (`Quality.GateDecided`) records the contract's outcome and the mandatory criteria that did not pass, once per draft. Migration `0018_gate_criteria.sql` converts the verdict table and adds `kernel.gate_verdict`.
- **Quality engine.** It runs at the gate as its own principal. It orders criteria deterministic before model and mandatory before advisory, stops at the first mandatory criterion that does not pass, retries an `Inconclusive` model answer, and records every result and the verdict. Built-ins `citation-coverage`, `max-length` and `contains-all` score the draft; the citation check became `citation-coverage`. A model evaluator decides a mandatory criterion only with a calibration record of at least 0.8; its judge is the cheapest offering that meets its requirements and is independent of the draft's offering; its call is journaled and charged like any model call.
- **Remediation.** `revise max N` asks for a new draft and quotes the failed criteria's evidence as untrusted data; `fail` fails the execution when revisions run out; with no `remediate` block a failed gate fails at once.
- **Deployment.** Each `accept` compiles into a gate: criteria in the form `Evaluator(args) op number`, declared evaluators bound to built-ins, calibration attached, and everything that cannot run reported, including a mandatory model criterion without calibration and remediation steps that do not run.
- **Tests.** Kernel: results and gate verdicts recorded once per draft, only by the quality engine. Runtime: a draft that passes every criterion; a failed built-in criterion that stops the gate and is revised from its evidence; a gate that fails after its revisions; a mandatory model criterion without calibration; an unknown model family; a low-confidence answer asked again; an unbound evaluator; the reported remediation steps; the built-ins. PostgreSQL: results and verdicts survive a reopen. CLI: Market Brief runs its whole gate from a quality file, recorded and against an HTTP provider.

## Not built

- Producing calibration records from gold sets (`aos calibrate`).
- `escalate model`, waivers and human review.
- The `calibrated`, `fallback`, `inconclusive` and `audit` contract clauses.
- Application evaluators in the T1 sandbox, and CEL criteria over typed artifact fields.

## Not in this decision

- Producing calibration records from gold sets (`aos calibrate`), audit sampling, and the `calibrated`, `fallback`, `inconclusive` and `audit` contract clauses.
- Human evaluators, waivers, L3 and L4, and weighted or k-of-n aggregation.
- Application evaluators in the T1 sandbox.

## Open questions for review

1. Is a built-in registry bound by the deployment the right way to run deterministic evaluators until the T1 sandbox exists? Proposed: yes.
2. Should calibration records come from a file now, with gold-set calibration next? Proposed: yes. The alternative builds gold sets in this step, which roughly doubles it.
3. When a model family is unknown, as with a pinned offering in a local run, should the result be `Inconclusive`? Proposed: yes, so independence is never assumed.
4. Which built-ins ship first? Proposed: `citation-coverage`, plus two generic checks: `max-length` and `contains-all` (named required terms present).
5. Is a minimum agreement lower bound of 0.8 the right default until contracts can declare `calibrated`? Proposed: yes.
