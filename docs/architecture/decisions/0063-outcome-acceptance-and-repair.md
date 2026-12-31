# 0063 — An execution completes only when its declared outcome is accepted; a rejected outcome is repaired by the smallest admitted change

| Field | Value |
|---|---|
| Status | Accepted (2026-12-30), with the answers under "Questions decided". Points 16 to 23 are a direction, not a decision to build. Points 1 to 9 and 14 are built, and the kernel's side of points 10 to 13 and 15; see Built |
| Date | 2026-12-30 |
| Affects | AOL §4.5 (`objective`), §4.6 (`accept`) and the grammar; Domain Model §5.1 (objective satisfaction), §5.2 (work item origin `remediation`), §10.3 (gates), §12.1 (execution completion), §13 (commands and events); Runtime §6.1 (planner), §6.3 (quality engine) |
| Builds on | [ADR-0006](0006-quality-dominance-and-independent-gates.md) (a mandatory gate guards objective satisfaction and completion), [ADR-0024](0024-lineage-based-invalidation.md) (policy decides the response to a replaced input), [ADR-0027](0027-optimize-expected-cost-of-accepted-outcome.md) (lowest expected cost among acceptable options), [ADR-0031](0031-evaluation-order-verdicts-and-calibration.md) (verdicts and calibration), [ADR-0032](0032-remediation-feedback-as-untrusted-data.md) (feedback is untrusted data), [ADR-0041](0041-artifact-references-and-versions.md) (versions and what each step read), [ADR-0044](0044-running-a-contracts-criteria.md) (the quality engine) |
| DevWeave | AOS-ADR-0063-OUTCOME-ACCEPTANCE, revision 2, approved on 2026-12-30. Requirements: AOS-REQ-OUTCOME-ACCEPTANCE (points 1 to 9) and AOS-REQ-OUTCOME-REPAIR (points 10 to 15) |

## Context

Every work item can pass its own contract while the final result still misses the goal. ADR-0006 already says that objective satisfaction and execution completion wait for their gates. Domain Model §5.1 says the same. The runtime does not do it.

Checked against master at `ee4a138`, by reading the code and running small programs:

| Fact | Effect |
|---|---|
| `outcome` is compiled and never read by a run | An execution completes when every work item has finished, whatever the outcome says |
| The compiler does not check what an `outcome` names | `outcome answer = nothing.output` compiles |
| `accept` is refused inside an objective, other than on a work item | No contract can judge an outcome |
| A contract argument can only be a work item's output | A contract given the application's input compiles, and its result is always `Inconclusive` |
| The kernel records gate verdicts and never checks them | Only the runner stops a rejected draft. The kernel would admit its publication, and a completion after it |
| A work item has one step (`step-exists`) | Finished work cannot run again. The kernel accepts version 2 of an artifact, and nothing produces one |
| A work item receives only the first artifact its arguments name | `Join(first.output, second.output)` is sent `first` alone, with no warning |

Two things needed for repair already exist. Each step and model call records the exact artifact versions it read (ADR-0041), so what went into a result can be traced. Each criterion records its score, confidence, rationale and evidence (ADR-0044).

## Decision

**An objective's outcome may carry a contract. The kernel completes the execution only when that contract has passed on the current version of the outcome's artifact. When it fails, the runtime makes one bounded, recorded repair at a time and keeps all work the repair does not replace.**

### Declaring it

1. **The contract goes on the `outcome` line,** in the form a work item already uses:

   ```aol
   objective Answer achievement {
     work gather = Gather(question) by Researcher
     work compose = Compose(question, gather.output) by Writer accept Sourced(gather.output)
     outcome report = compose.output accept AnswersTheQuestion(question)
   }
   ```

   The compiler refuses an `outcome` that is not the output of a work item in the same objective, and a contract whose subject type is not that item's artifact type.
2. **A contract argument may be an application input,** on an outcome or on a work item. An execution stores one input text today, so it must be the application's one input without a default. Any other argument is refused when the module is compiled or deployed, instead of giving `Inconclusive` in a run. The judge is given the input recorded when the execution started, never an agent's restatement of it. An outcome contract that does not take the input cannot compare the result with the goal, so deploying one gives a warning. It is not refused, because a check of length or citations needs no input.
3. **The two contracts stay separate.** Passing `Sourced` never counts as passing `AnswersTheQuestion`.
4. **An outcome contract is not compulsory, and every execution that ends says how its outcome stands.** The final event, the API and the CLI show the acceptance and the artifact that is the outcome:

   | Acceptance | Meaning | The execution ends |
   |---|---|---|
   | `Accepted` | Every mandatory criterion passed | `Completed` |
   | `Rejected` | A mandatory criterion failed and no repair is left | `Failed` |
   | `Inconclusive` | The outcome could not be judged | `Failed` |
   | `NotEvaluated` | There is no outcome contract, or the execution ended before the outcome was judged | `Completed` without a contract, otherwise `Failed` or `Cancelled` |

   A rejected outcome never ends `Completed`. ADR-0006 and Domain Model §12.1 already make completion wait for the final gates.

### Enforcing it

5. **The kernel guards completion.** `StartExecution` records the outcome: its name, its work item and its contract, if any. A later deployment therefore cannot drop the check from a running execution. `CompleteExecution` is refused with `outcome-missing` when that work item has published nothing, and with `outcome-not-accepted` unless the latest verdict on the latest version is `Passed`. ADR-0006 also lets an authorized person waive a gate. Waivers are not built. When they are, a waived outcome may complete and is shown as `Waived`, never as `Accepted`.
6. **The quality engine judges the outcome,** as its own principal, after every work item has finished. The verdict names an artifact version and its hash, not a draft. The judge must be independent of the model that wrote that version, as ADR-0044 requires.
7. **All mandatory criteria run, even after one fails.** ADR-0031 stops at the first failure by default. A repair needs the whole list, or each round would find only the next problem.

### Reporting a failure

8. **A rejected outcome has a report,** built from what is recorded: the outcome and version judged, each criterion's result, score, threshold, confidence, rationale and evidence, and the versions that fed the result.
9. **The report does not name a culprit or a repair.** An evaluator says what is wrong. It does not steer the execution. Where the cause is unknown, the report says so.

### Repairing it

10. **A repair is an admitted command.** `ProposeRepair` names the verdict it answers, the failed criteria it addresses, its kind and its target. Only the runtime's own principal issues it in the first slice. The kernel checks the round limit, the budget and that the verdict is current. It records refusals as it does for any command.
11. **A repair is a new work item with origin `remediation`,** which Domain Model §5.2 already lists. Finished steps stay finished. This does not change how an item revises its own draft before it is accepted (`RevisionRequested` in §5.2): that stays the same item. The repair runs under the target's agent, with that agent's autonomy and grants. It reads the rejected version, the inputs the target read, and the report as untrusted data. It publishes the next version of the target's artifact, which must pass the target's own contract before the outcome is judged again.
12. **Everything else is kept.** No other work item runs again. An item that read the replaced version is listed in the repair's event. It is not run again, which is ADR-0024's default, and it cannot affect the outcome, because dependencies have no cycles.
13. **The first slice has one repair rule:** `revise max N` in the outcome's contract revises the work item that produced the outcome. That one repair is given every failed criterion. The rule is fixed, so it needs no diagnosis, no estimate and no model to choose it: the failed verdict and the contract authorize it.
14. **`Inconclusive` is not a reason to repair.** It means the check could not decide, so changing the work would be a guess. The criterion is evaluated again under the usual retry rule. If it stays `Inconclusive`, the execution fails and says the outcome could not be judged.
15. **It always ends.** When the rounds are used up or a repair does not fit the budget, the execution ends `Failed` with the report. The last version stays readable and is marked not accepted.

### Direction for later slices

Points 16 to 23 set the direction. They are confirmed in a record of their own before they are built, because the planner they rest on does not exist yet.

16. **One repair for each distinct cause.** A **repair group** links one likely cause to the failed criteria it explains. A group may explain several criteria, and a criterion may belong to several groups. A group is a runtime record. It adds no AOL form.
17. **Diagnosis is a step of its own.** The planner's principal does it, never the quality engine or the agent that will do the repair. Each cause cites recorded evidence. A diagnosis cannot add, remove or change a criterion's result.
18. **The kernel checks what can be checked.** Every group names failed criteria of the current verdict, and every failed mandatory criterion is in a group. The kernel does not judge whether a cause is right.
19. **An uncertain cause starts no new work.** It goes to a person, or the round uses the fixed rule of point 13, which needs no diagnosis.
20. **A round ends with one new version of the outcome.** Groups that do not depend on each other run at the same time, and a group may wait for another. No two groups publish the same artifact. Then one repair of the outcome's work item (point 11) reads all their results, and the whole outcome contract is judged again. The round counts once against `max N`, however many groups it has.
21. **A group's result has its own contract.** An outcome's criteria are written for the outcome's type, and the compiler refuses them on another type (`AOL3011`). Added research is therefore judged by a contract for research. A group without one is marked not evaluated. Passing it never changes a criterion of the outcome.
22. **More kinds of repair** become possible:

    | Kind | Answers | Needs first |
    |---|---|---|
    | Revise an earlier item | Wrong information in a source | Running the items between it and the outcome again, as new repair items |
    | Add work | Missing information or analysis | The planner (Runtime §6.1) |
    | Reconcile | Two valid results that conflict | A work item that reads both |
    | Replan | The goal was misunderstood | The planner, and `plan by os` with limits (AOL §4.5) |

23. **Choosing between repairs follows ADR-0027.** Repairs that cannot plausibly pass are dropped, and the lowest expected cost to an accepted outcome wins, counting the chance that a repair fails. This waits for the estimates of ADR-0028, which are not built. Until then no probability is shown or used.

## Slices

| Slice | Contains | Kind |
|---|---|---|
| 0 | A work item receives every input its arguments name, including the application's input | Required first. It is a defect, and is fixed on its own (AOS-W-WORK-ITEM-INPUTS) |
| 1a | Points 1 to 9: declare, judge, guard completion, report. A failed outcome fails the execution | Required |
| 1b | Points 10 to 15: the `revise` repair | Required for `remediate` to work on an outcome |
| 2 | Points 16 to 22: diagnosis, repair groups and more kinds of repair | Optional. Needs the planner and spend limits per agent first |
| 3 | Point 23: choosing by expected cost | Optional. Needs cost and success estimates first |

## Alternatives considered

- **Run every work item again.** Simple. It pays again for valid work and may replace good results with worse ones.
- **Reopen the finished work item.** It needs no new item, but a finished item is final in Domain Model §5.2, and its step, inputs and verdict would then describe two different runs.
- **One repair for each failed criterion.** Easy to trace. Criteria that fail for one reason would pay for the same work several times.
- **One repair for all failures, in every slice.** It is right for the first slice, which has one target. With several kinds of repair, it gives work that is hard to judge or to trace to a cause.
- **Let the evaluator suggest the repair.** Fewer parts. The judge would then steer the execution it judges, and its text is untrusted data (ADR-0032).
- **Make the outcome contract compulsory.** Clearer results. Every application would need a built-in check or a calibrated judge before its first run, and people would write empty contracts to get past the rule.
- **Put the contract on the last work item.** It works today for one output. It cannot see the question, it mixes local quality with the goal, and nothing stops completion if the last item changes.
- **Add a `coordinate adaptive` construct.** `plan by os`, `limit` and `competing … select best` already cover it in the design.
- **Check the outcome only in the runner.** Less work. A second host or a defect in the runner could then complete an execution whose outcome failed, which ADR-0006 forbids.

## Consequences

- A completed execution says whether its result was accepted, only finished, or not judged at all.
- Applications without an outcome contract run as before and now show `NotEvaluated`.
- A module whose `outcome` names no work item stops compiling.
- Judging costs money and time. The judge's calls count when a money limit is split into equal reservations, as they do for a gate. Since [ADR-0069](0069-money-left-and-waiting.md), a call reserves less than its share when less is left.
- A mandatory model criterion on an outcome needs a calibration record of at least 0.8 (ADR-0044), as on a work item.
- The compiled module gains a field. The canonical JSON writes empty fields, so this one must be left out when absent. Otherwise every existing package would change its identity (ADR-0045).
- The kernel gains commands, events and a table. The migration number is set when it is built.
- The kernel still does not check work item gates before publication. That gap against ADR-0006 needs its own fix.

## How it will be checked

Two things need proof, and one kind of test cannot prove both.

### The runtime obeys the verdict

These tests use scripted answers, so they cost nothing and give the same result every time. Each one that rejects an outcome first asserts that every work item completed and passed its own contract. Otherwise it could pass because a work item failed.

| Area | What is shown |
|---|---|
| Rejection | The execution is not accepted, and the report names exactly the failed criteria |
| Kernel guard | `CompleteExecution` sent directly is refused without a passing verdict, with a verdict on an older version, and after a deployment that dropped the contract. Only the quality engine can record a verdict |
| Repair | One repair adds one work item with a name of its own. It is given every failed criterion. The original items keep their versions and make no new model calls |
| After a repair | The whole outcome contract is judged again. A repair that passes its own contract and still misses the outcome leaves the outcome rejected |
| Limits | The round limit and the budget each end the execution as `Failed`. An action the agent may not take is refused in a repair too |
| Unclear verdict | It is neither accepted nor repaired. The execution fails and says that the outcome could not be judged |
| Acceptance | An outcome that passes is accepted at once, with no repair, even when an artifact was not used |
| Earlier failure | A work item that fails its own contract is handled there, and the outcome is not judged |
| Restart | A run stopped during a repair continues it and repeats no model call that was answered |
| No contract | The existing samples still run, and show `NotEvaluated` |
| Every ending | Each way an execution can end shows one of the four acceptance values, and `Rejected` never appears with `Completed` |
| The goal is judged | The judge is sent the input as recorded at the start, also when an agent restated it. A contract that does not take the input gives a warning |

### The judge reaches the right verdict

A scripted verdict says nothing about this. It is measured with `aos calibrate`: each case is a result, its inputs, and a label saying whether it should pass. A judge needs a lower bound of 0.8, so each evaluator needs at least 16 distinct cases ([calibration guide](../../operations/calibration.md)). Sixteen allow no mistake, 25 allow one and 33 allow two. Acceptable and unacceptable results must both be present, and nothing but the content may tell them apart: not length, wording or order. These calls go to a real provider and cost money.

| Case: every work item is right, and the result is wrong | Can a judge decide it now? |
|---|---|
| The report describes the market and never answers whether to enter it | Yes, from the question and the report |
| One of three requested regions was never researched | Yes, from the question and the report |
| Two valid findings contradict each other, and the report does not say so | Yes, when it is given both findings |
| The recommendation goes against the evidence or a stated limit | Yes, when it is given the evidence |
| The report is accurate and is not usable by the reader it was asked for | Yes, from the question and the report |
| Figures from different periods are compared as if they were the same | Yes, when it is given the sources |
| Correct figures are added up wrongly | Not reliably. It needs a built-in arithmetic check, which does not exist |
| Parts of an application work, and together they let a user reach another user's data | No. Someone has to run the application. No evaluator can run code yet (ADR-0044) |

The first three are built first. They cover the goal, the scope and the combination of results.

## Built

- **Kernel (points 5 and 6, and the recorded part of point 4).**
  - `StartExecution` may name the outcome: its name, its work item and its contract. They are stored with the execution and never change.
  - `RecordOutcomeVerdict` records a verdict on one published version of the outcome, by its number and hash. It needs the action `quality.verdict`, and it is refused for every issuer that is not the runtime, whatever that issuer is granted (`outcome-verdict-not-runtime`). A `Passed` or `Failed` verdict is final for its version. An `Inconclusive` one may be followed by another.
  - `CompleteExecution` is refused with `outcome-missing` when a named outcome has published nothing, with or without a contract, and with `outcome-not-accepted` unless the latest verdict on the latest version is `Passed`.
  - The event that ends an execution names its acceptance, also when the execution fails, is cancelled or passes its deadline. An execution can be accepted and still end as `Failed` or `Cancelled`, for example when it is cancelled after its verdict. `Rejected` never appears with `Completed`.
  - Migration `0033_outcomes.sql` stores the outcome and its verdicts. An execution started before it has no outcome and shows `NotEvaluated`.
- **Judging (points 2, 3, 6, 7, 9 and 14).**
  - A run and the REST API name the outcome when they start an execution. The quality engine judges its current version after the last work item. It uses the evaluators, the calibration, the judges and the retries of a work gate, and shares no answer with one.
  - The verdict carries every criterion's result: outcome, score, rule, confidence, rationale and evidence. The kernel refuses a verdict that does not follow from its results (`verdict-contradicts-results`). Migration `0034_outcome_results.sql` stores them.
  - A mandatory criterion that failed rejects the outcome, also when another could not be decided. A judge that never answers leaves its criterion `Inconclusive`, and the other mandatory criteria still run.
  - An advisory criterion runs only when every mandatory one passed. If its call may not be made, for example because the budget is used up, the execution still completes. If its judge never answers, the execution fails, as at a work gate, because the kernel completes no execution with an unanswered model call.
  - When a judge's call is refused, or the outcome fails its content hash, the execution fails as `NotEvaluated`.
  - A stopped run continues where it stopped. Answered judge calls are read from the journal, and the built-in checks run again.
  - A host whose application does not declare the recorded contract does not judge the outcome and does not end the execution.
  - Each judge call takes an equal share of a money limit, like the calls of a work gate.
- **Packages built before outcomes were checked (points 1 and 2).** The compiler refuses an outcome that is not a work item's output, and a contract argument the runtime cannot supply. A package that already contains one of these, and has no outcome contract, still deploys. Deployment reports it. Such an outcome is not recorded, and a criterion that reads such an argument is `Inconclusive`.

- **Reading it (points 4, 8 and 9).**
  - The API's answer about an execution gained `acceptance`, null while it runs, and `outcome`. Both are added fields, so an older client still reads the answer.
  - `GET /v1/executions/{id}/outcome` returns the report, also for an execution that has no outcome contract. The .NET client and `aos run --local` show the same, built by the same code from what the execution recorded.
  - A rejected outcome has the cause `Unknown`. The report names no work item to blame and proposes no repair.
  - The report shows a judge's rationale, which the explanation of a step withholds. A caller needs the same grant as for the events, which already hold it. The report names the judge's offering, so a reader can tell a model's words from the runtime's.
  - The versions that fed the outcome are those its steps pinned when they began, followed back through the work. A message read in a space, or a tool's answer, is not a version and is not listed.

- **Repair, the kernel's side (points 10 to 13 and 15).**
  - The execution records the `revise max N` of its outcome's contract when it starts: 1 when it gives no number, and 0 without `revise`. A later deployment does not change it.
  - `ProposeRepair` names the rejected version, by its number and hash, and the criteria that failed on it. It also names the kind `revise`, the work item to revise, and the least the repair needs from the budget. It needs the action `work.repair`, which only the host is granted, and it is refused for an agent or a person whatever they are granted (`repair-not-runtime`).
  - The kernel admits it for the latest verdict on the current version (`verdict-not-current`), when that verdict is `Failed` (`verdict-not-failed`), for every criterion that failed and no other (`repair-criteria`), and while a round is left (`repair-limit`). All other work and any earlier repair must have finished (`work-unfinished`).
  - What the repair needs is checked against each limit on calls, money and tokens, and refused as a call would be. Nothing is reserved, and each call of the repair is checked again when it is made. A need that is left out for a limited resource is refused.
  - An admitted repair adds one work item, for example `compose~repair-1`. The kernel names it and takes its agent from the target's finished step. Its step cannot begin under another agent (`repair-agent`), so the same rules and grants apply to it.
  - The repair publishes the next version of its target's artifact, once. After a verdict that did not pass, nothing else publishes a version of the outcome (`repair-required`), so no new version gets round the limit or replaces a result that could not be judged.
  - The event `WorkItem.Repair` has the origin `remediation`, the round, the limit, the version and criteria it answers, and the work items that read the replaced version.
  - Migration `0035_outcome_repairs.sql` stores the limit and the repairs. An execution started before it allows none.

Not built: carrying the repair out in a run (points 11, 13 and 15). No run asks for a repair yet, so a rejected outcome still ends the execution, and deployment reports that `revise` is not run.

## Questions decided

The owner accepted these answers with the record, on 2026-12-30.

1. **Is the outcome contract optional?** Yes. `NotEvaluated` is shown when it is missing.
2. **Do all mandatory criteria run on an outcome after one fails?** Yes. It costs more judge calls per round and saves whole rounds.
3. **Is money held back for a repair round?** No. The judge's calls are counted from the start. A repair that does not fit is refused, and the report says so.
4. **Is a failed outcome offered to a person before the execution fails?** Not in the first slice. Approvals exist (ADR-0056), but waivers do not.
5. **Must the judge be independent of every model that fed the result?** No, only of the one that wrote it, as for gates today.

## Still open

**Should a diagnosis need measured accuracy before it may start new work, as a judge does before it decides a mandatory criterion?** Proposed: yes. This waits for the record of slice 2.
