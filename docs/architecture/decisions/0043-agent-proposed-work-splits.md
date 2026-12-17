# 0043 — An agent may split its own open work item into dependent items, admitted under `work.split` and limited by the depth in its autonomy; the parent joins their outputs

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Built; see Built below |
| Date | 2026-12-17 |
| Affects | Domain Model §4.3 (AutonomyBoundary: "may split assigned work up to depth N"), §5.2 (WorkItem `parent`); AOL §2 (`allow split depth <= N`); Runtime §4.4 (autonomy and policy action keys, RT-14); MVP milestone M2 (agent-proposed work splits within autonomy limits) |
| Builds on | [ADR-0005](0005-default-deny-and-non-widening-delegation.md) (default deny; the most restrictive rule wins), [ADR-0007](0007-hierarchical-reserve-commit-budgets.md) (budgets), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (step journal), [ADR-0031](0031-evaluation-order-verdicts-and-calibration.md) and [ADR-0032](0032-remediation-feedback-as-untrusted-data.md) (gates and revisions), [ADR-0037](0037-autonomy-action-vocabulary-mapping.md) (`work.split` is the key reserved for splits), [ADR-0039](0039-tool-gateway-and-capability-invocation.md) (model-chosen tools), [ADR-0041](0041-artifact-references-and-versions.md) (pinned inputs) |
| Requirement | DevWeave `AOS-REQ-AGENT-WORK-SPLITS` (accepted): AC-1 admitted at depth 1 and run in dependency order; AC-2 a deeper split refused with its reason recorded; AC-3 no split admitted when autonomy denies splitting |

## Context

M2 requires agents to propose splitting work within their autonomy. The action key `work.split` is reserved in ADR-0037, and the `split` verb is accepted by the language but reported as not enforced. The accepted requirement gives three acceptance criteria, listed above.

The spec fixes part of the vocabulary. The autonomy boundary lets an agent split its assigned work up to depth N (Domain Model §4.3). A work item may name a `parent` when it is a split (§5.2). The rule form is `allow split depth <= N` (AOL §2). Nothing in the spec says how a split is proposed, named, ordered, fed or finished. Those are the decisions below.

Three facts about today's runtime shape them. The host issues `BeginStep`, so the kernel does not know which agent a step runs for. Every tool call is first admitted as `InvokeCapability` under `capability.invoke`, and the runner fails the execution on a refusal there. A step's output is what its model wrote, which for a step that splits is a plan, not the work.

## Decision

1. **A split is a command.** An agent proposes a split with `ProposeSplit`, issued with origin `agent` and admitted under `work.split`. On admission the kernel records a `WorkItem.Split` event naming the parent, the new items, their depths and their dependencies.
2. **Only the agent working on the parent splits it, and only while its step is open.** `BeginStep` records the agent the step runs for. A split is admitted only if its issuer is that agent and the parent's step has no outcome yet.
3. **Depth counts from the declared item.** A declared work item has depth 0. Each item a split creates has the parent's depth plus one. A split is admitted only if every new item's depth is at most the proposer's limit N. With N = 1, a declared item may split into depth-1 items, and a depth-1 item cannot split further. The autonomy stage makes this check, because it reads the limit from the autonomy constraint. A refusal is `split-too-deep` and is recorded like any other refusal (AC-2).
4. **Autonomy is default-deny, and the depth is a limit on the rule.**
   - `allow split depth <= N` installs one constraint under `work.split` for the agent, carrying the limit N. The autonomy constraint gains an optional limit for this. Constraints without one keep their current meaning.
   - No `split` rule, or `deny split`, admits no split (AC-3).
   - A bare `allow split` with no depth is not installed. The deployment reports it as a warning, so it is never dropped silently (Runtime §4.4).
   - When an agent, its traits and its base allow splitting with different depths, the smallest depth wins (ADR-0005).
5. **Names are the parent's name plus the child's.** A split item is named `parent/child`, for example `compose/outline`. The proposer chooses the child names. A repeated child name in one split, or a name already in the execution, is refused.
6. **Items run in dependency order and read the parent's inputs.** A split item may name only its own siblings as dependencies, and it waits for them as declared work does (AC-1). A cycle among siblings is refused. An item with no sibling dependency reads the parent's pinned inputs (ADR-0041): the same versions the parent read when its step began, not the parent's output.
7. **The parent joins its items.** The parent's step stays open while its items run. When every item has completed, the parent's model gets one more turn. Its input is the items' outputs, recorded as the versions it reads (ADR-0041), and its answer is the parent's draft. That draft is published as the parent's artifact and goes through the parent's gate, if it has one, as any draft does (ADR-0031, ADR-0032). Declared items that depend on the parent therefore read the joined result, never the plan.
8. **Split items run under the proposer and inherit the parent's resources.** Each split item is assigned to the proposing agent and runs under its autonomy and grants. It uses the parent's offering and the parent's per-item budget reserve. The budget stages apply to it as to any work item (ADR-0007), so the execution's budget still bounds a large split.
9. **The model proposes through a tool that is not a capability.**
   - The model proposes a split with a built-in `split` tool in its tool loop (ADR-0039). The tool is offered only to agents whose autonomy allows splitting, as `post` is offered only inside a space.
   - A split call is admitted as `ProposeSplit` under `work.split`, never as `InvokeCapability`, so splitting does not require `allow tools`.
   - The call's answer to the model is the admission result. A refused split answers with its rule, as a refused post does, and the step does not fail.
   - The answer is journaled with the turn, as other tool answers are, so a resumed run replays it.
10. **Size limits live in the admission catalog.** A split of more than 10 items is refused, and so is a split that would take the execution past 50 split items. These are catalog values with defaults, so a deployment can change them without a kernel change. AOL's `limit`s (§4.5) belong to `plan by <Agent>`, which plans an objective, not to splitting assigned work. A language form for split limits needs its own decision.
11. **An execution cannot finish with a split unjoined.** `CompleteExecution` is refused while any split item or split parent has no completed step. A split item can never be dropped silently.
12. **Storage.** A split item is a work item, so it gets a step when it runs, through the existing step journal. Its parent and depth go in a new kernel table, `kernel.split_item`, keyed by execution and item name. The step's agent is a new column on `kernel.step`. Both are added by the next free migration.

## Alternatives considered

- **Host-declared splits.** The host lists split items in the plan. Simpler, but the agent proposes nothing, so AC-1 is not met.
- **The runner issues the proposal.** Keeps the model out of the loop, but the decision to split is then the runner's, not the agent's.
- **Depth as a separate policy rule.** Would keep autonomy and depth apart. ADR-0037 maps each autonomy verb to one key, and a second key for depth would split one action across two.
- **Split items read the parent's output.** Rejected: when a step splits, its output is the plan, not the work's input, and declared dependents would read the plan too.
- **A designated result item becomes the parent's output.** No extra model call. Rejected: the parent's gate has no draft of its own to judge or revise, and the result item's output need not have the parent's artifact type.
- **Require `allow tools` for the split tool.** Rejected: splitting is governed by `work.split`. Coupling it to `capability.invoke` would let a run fail on the wrong rule.

## Consequences

- The autonomy constraint gains an optional limit, and limits merge to the smallest.
- `BeginStep` records the step's agent.
- A parent's step can stay open across its items' steps. Each split costs one extra model call, for the join.
- The runner's plan grows during a run, so the runner reads split items and open parents from the execution state, not from a fixed list.
- `CompleteExecution` gains a guard for unfinished splits.
- The next free migrations add `kernel.split_item` and the step's agent column.

## Decisions taken on acceptance

The proposed answers to the open questions were accepted: depth counts from the declared item; the parent joins in a final model turn; the size limits default to 10 items per split and 50 per execution; a split item reads only its siblings and the parent's pinned inputs; split items keep readable `parent/child` names.

## Decided while building

1. **How a split's answer is journaled.** A tool answer is normally journaled by completing an `InvokeCapability` intent, which a split never has (decision 9). The runtime therefore records a built-in tool's answer with a new command, `RecordToolAnswer`, admitted under `step.record` and accepted only for built-in tools whose effect is an admitted command (today only `split`). The answer joins the same journal as other tool answers, so a resumed run replays it, refusals included.
2. **Where the join message sits.** The items' outputs are a user message placed just before the joining turn's answer, so every later turn, and a resumed run, sees the same conversation.
3. **Where a split item's plan goes.** The proposer's text for an item goes with the item's input, after its sources, never into its instruction. It is the model's own text and keeps the rank of input.
4. **Split items run one at a time, in dependency order.** Siblings that could run together still run in sequence. This keeps the run simple and meets AC-1; parallel siblings can come later.
5. **Rounds.** One step may split and join at most 5 times before the runner stops it. The model's tool rounds bound it too.
6. **Artifact type.** A split item publishes its output as `Text`, since it is input for the join, not the parent's artifact.

## Built

- **Kernel.** `ProposeSplit` is admitted under `work.split`. Admission checks the shape (names, no `/`, unique, dependencies only on siblings, no cycle), the state (the parent's step is open and runs for the issuer, no name in use), the catalog's size limits, and, at the autonomy stage, the depth (`split-too-deep`). An admitted split records `WorkItem.Split` and its items with parent, depth, agent, part and dependencies. `BeginStep` records the step's agent. `CompleteExecution` is refused while a split item has no completed step (`split-unfinished`). `RecordToolAnswer` records a built-in tool's answer.
- **Autonomy.** `AutonomyConstraint` carries an optional limit, and the catalog gives each agent's split depth, the smallest of its allows. `allow split depth <= N` installs with its depth; a bare `allow split` is reported and not installed; `deny split` installs. The language merges split allows to the smaller depth and reports a larger one as widening.
- **Agent loop.** A step whose agent may split runs the turn path with a built-in `split` tool. A split call is admitted as `ProposeSplit`, never as a capability; a refusal is the model's answer, and the step carries on. A step whose items are not done returns waiting. When they are done, the next turn reads their outputs, recorded as the versions it reads, and only joined answers count as drafts for the gate.
- **Runner.** A waiting step's items run in dependency order, each under the proposer with the parent's offering, reserve and tools, reading its siblings' outputs or the parent's pinned inputs. A split item may split again within its depth. The parent then runs again to join.
- **Storage.** Migration `0017_work_splits.sql` adds `kernel.split_item` and the step's agent column. A tool-call journal row may be written with its answer.
- **Tests.** Kernel: AC-1 admission, AC-2 refusal at depth with its recorded rejection, AC-3 for deny and default deny, an allow without a depth, the assignee and open-step rules, malformed splits, size limits, the completion guard, and recorded answers. Runtime: an end-to-end run whose items, proposed out of order, run in dependency order before the parent joins them; a refused split answered to the model; deployment rules for bare, denied and bounded splits. Language: depth merge and widening. PostgreSQL: a split, its items and its recorded answer survive a reopen.

### Not built

- **A language form for split limits.** The size limits are catalog defaults.
- **Live model splitting.** The path is tested with scripted turns, not with a real model choosing to split.
- **Parallel siblings.** Independent split items run one after another.
- **Split items in a space.** A split item does not post to its parent's space.

## Open questions for review

1. Is depth counted from the declared item, as in decision 3? Proposed: yes. It matches "depth 1" in AC-1 and AC-2.
2. Should the parent join by a final model turn (decision 7), or should one designated item's output become the parent's? Proposed: a final turn, so the parent's gate keeps working.
3. Are 10 items per split and 50 per execution the right defaults? Proposed as catalog defaults until a language form carries real values.
4. May a split item read anything besides its siblings and the parent's pinned inputs? Proposed: no.
5. Are readable `parent/child` names enough for the trace, or should split items get generated identifiers? Proposed: readable names.
