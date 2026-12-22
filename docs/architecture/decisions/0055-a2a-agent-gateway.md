# 0055 — External agents are reached over A2A through an agent gateway, and each hand-over is an admitted `DelegateExternal` command

| Field | Value |
|---|---|
| Status | Proposed (2026-12-22). The owner agreed points 1 to 3 and approved the High risk on 2026-12-22; a person accepts it in DevWeave. First slice built (admission); second slice built (sending and following the task, AOS-W-A2A-TASK-FOLLOWING) |
| Date | 2026-12-22 |
| Affects | Charter §10.5 (external agent registries) and §14.8 (federation); Runtime §4.4 (autonomy action keys); ADR-0051 open question 2 |
| Builds on | [ADR-0005](0005-default-deny-and-non-widening-delegation.md) (default deny), [ADR-0007](0007-hierarchical-reserve-commit-budgets.md) (reserve before spend), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (journal before effect), [ADR-0039](0039-tool-gateway-and-capability-invocation.md) (gateways behind ports), [ADR-0051](0051-delegate-command.md) (the `Delegate` command) |
| Requirement | DevWeave `AOS-REQ-A2A-OUTBOUND`; design item `AOS-ADR-A2A-GATEWAY`. First slice: work item AOS-W-A2A-GATEWAY-ADMISSION (AC-2, AC-3, AC-4, AC-5, AC-9) |

## Context

Agent2Agent (A2A, version 1.0) is an open protocol for agents built by different parties. A client reads an agent's Agent Card at `/.well-known/agent-card.json`, sends it a message, follows the task the message starts, and reads the artifacts the task returns. AgentOS agents can work only with agents of the same application. An outside agent is run by someone else: AgentOS cannot see its steps, limit what it spends or trust what it returns, so the hand-over must be governed on our side.

The design item `AOS-ADR-A2A-GATEWAY` chose an agent gateway with its own port, with each hand-over admitted under `coordination.delegate`. It left one conflict open, recorded as ADR-0051 open question 2: `Delegate` accepts only a delegatee in the delegator's collaboration space, and an external agent is never in one.

## Decision

1. **A separate command, `DelegateExternal`, admitted under `coordination.delegate`.** This answers ADR-0051 open question 2. `Delegate` keeps its same-space rule unchanged. `DelegateExternal` is checked under the same action key, so `deny delegate`, or no `allow delegate` rule, refuses it at the autonomy stage (`delegate-denied`), as it does `Delegate`. In place of the space and authority rules, it has its own:
   - **Declared agent.** The external agent must be named in the deployment's agents file. Otherwise admission refuses with `external-agent-unknown`.
   - **Unchanged card.** The payload carries the hash of the Agent Card the runtime read just before. It must equal the hash recorded when the application was deployed. Otherwise admission refuses with `agent-card-changed`, naming both hashes.
   - **Price reserved.** The declared price per task is reserved from the money budget, like a model call's worst case (ADR-0007). A delegation that would pass the limit is refused at the budget stage with `money-exhausted`.
   - **State.** The execution runs, the work item is open, and the issuer is the agent working on it (`delegate-not-open`, `delegate-not-assignee`). Only one external delegation per work item is open at a time (`external-delegation-open`).
2. **The agents file names every external agent.** It is a JSON file, named at deployment, with each agent's name, Agent Card address, the skill it may be used for, the price per task in USD, and the name of the environment variable that holds its key. It never holds a key. Only `https` addresses are accepted, or `http` on this machine. Agents are never discovered at run time.
3. **The card is read at deployment.** Each agent's card is read, its skill checked, and the SHA-256 of its bytes recorded in the catalog. A changed card stops delegations to that agent until the application is deployed again.
4. **The agent gateway is a port.** `IAgentGateway` reads a card and sends a message; `A2AAgentGateway` is its first implementation, speaking the JSON-RPC binding. An A2A call made anywhere else is a review finding. Another protocol is another implementation, not a change to admission.
5. **Admitted, journaled, then sent.** The runtime reads the card, submits `DelegateExternal`, and sends the message only when admission accepts it. The commit records the delegation and its reservation before anything leaves. The message holds only the work item's goal and its declared inputs: no working memory, conversation, or key. The key travels only in the `Authorization` header.
6. **No AOL change yet.** Nothing in a running application issues `DelegateExternal` in this slice, as with `Delegate` (ADR-0051). Tests issue it directly. An agent tool and the AOL form that names an external agent come in a later slice.

Later slices, in the order of `AOS-REQ-A2A-OUTBOUND`, add: recording the task id and following the task on durable timers, with no second task after a restart (AC-8) and the error cases; publishing the artifact as the work item's draft, judging it by the same criterion check, and holding it for a person's check while no sandbox or calibration record covers it (AC-1, AC-6, AC-7, AC-10).

## Alternatives considered

- **Exempt `Delegate` from the same-space rule when the delegatee is external.** One command with two sets of rules, chosen by a field. A change to either set touches the other. Rejected.
- **An A2A agent as an ordinary tool.** Least to build, but an agent with `deny delegate` could still hand work over through a tool, and a tool returns one answer, not a long task. Rejected in `AOS-ADR-A2A-GATEWAY`.
- **Let the caller send the price.** Simpler, but a runtime could understate it. The price comes from the deployment's catalog. Rejected.

## Consequences

- `deny delegate` covers external agents too, and a second protocol adds a gateway, not a kernel change.
- A2A 1.0 has no field for price or usage, so the budget holds only the price the operator declares. It cannot limit what the external agent really spends.
- A harmless change to an Agent Card also stops delegations until the application is deployed again.
- A new kernel table, `kernel.external_delegation`, holds each delegation and its reservation (migration `0026`).
- ADR-0051 open question 2 is answered by point 1.

## Acceptance criteria for this slice

- **AC-2** Given an agent with `deny delegate`, when it delegates to an external agent, then admission refuses it at the autonomy stage and nothing is sent.
- **AC-3** Given an external agent that is not named in the agents file, when an agent tries to delegate to it, then the delegation is refused and nothing is sent.
- **AC-4** Given a declared price per task, when a delegation is requested, then that price is reserved first, and a delegation that would pass a budget limit is refused at the budget stage.
- **AC-5** Given a delegated work item, when the request to the external agent is captured, then it holds only that work item's goal and declared inputs, and no working memory, conversation or key value in the message body.
- **AC-9** Given an Agent Card that has changed since the deployment recorded it, when an agent delegates to that agent, then the delegation is refused with a reason naming the change.

## Implementation notes

- **Command.** `DelegateExternalPayload(WorkItemName, Agent, ObservedCardHash)` in `CommandEnvelope.cs`, type `DelegateExternal`, event `ExternalDelegation.Requested`. The event records the agent, skill, card hash and reserved price.
- **Admission.** `AdmissionPipeline`: the autonomy stage refuses it as `delegate-denied`; the state stage runs `TryCheckExternalDelegation`; the budget stage reserves the declared price when the deployment has a money limit. The catalog holds the declared agents (`DeclaredExternalAgent`, `AdmissionCatalog.WithExternalAgents`).
- **State.** `ExecutionState.ExternalDelegations` with `OpenExternalDelegationOf`. `MoneyCommitted` counts each reservation, so later model calls and delegations see it.
- **Storage.** The in-memory store and the PostgreSQL store (`kernel.external_delegation`, migration `0026_external_delegations.sql`, applied when the table is missing).
- **Gateway.** `src/AgentOS.Gateways/Agents`: `IAgentGateway`, `A2AAgentGateway` (JSON-RPC `SendMessage`, header `A2A-Version: 1.0`, the key only as `Authorization: Bearer`), and `ExternalAgentsFile`. The card's endpoint must be on the card's own host. Card and reply sizes are capped.
- **Not in the first slice.** Loading the agents file, task following and the error cases came in the second slice, below. Nothing in a running application issues `DelegateExternal` yet, and the result is not used yet.

## Second slice: sending the delegation and following its task

Work item AOS-W-A2A-TASK-FOLLOWING. It covers AC-8, the error cases, and loading the agents file at deployment.

- **AC-8** Given a host that stops at any point while it sends a delegation or follows its task, when a host starts again over the same store, then it follows the task again and never starts a second one.

How it works:

- **Deployment.** `AGENTOS_AGENTS_FILE` names the agents file. With `AGENTOS_APP`, the host reads every card it names before it serves anything (`ExternalAgentDirectory.LoadAsync`). It checks each card's skill and puts the card's hash in the catalog. If a card cannot be read, or lacks its skill, the host stops with exit code `1` and names the agent.
- **States.** An external delegation moves through these states:
  - `Requested` (admitted) goes to `Sending`.
  - `Sending` goes to `Running` once the agent's task id is known.
  - `Running` ends as `Completed` or `Failed`.
  - `Held` means the outcome is unknown and a person decides.

  Each move is the host-only command `RecordExternalDelegation`, event `ExternalDelegation.Updated`. Admission refuses:
  - a move by an agent (`external-record-by-agent`);
  - a move that is not allowed (`external-move`);
  - a changed task id (`task-id-changed`).

  An ended delegation settles at its reserved price, because A2A reports no cost. A held delegation keeps its reservation, and its work item gets no second delegation.
- **Journal before effect.** `ExternalDelegationFollower` runs in `ExternalDelegationWorker` every second. For each delegation it:
  1. sets the time-limit timer;
  2. records `Sending`;
  3. sends `SendMessage` under a message id fixed for the delegation;
  4. records the task id as `Running` before it does anything else with the task.

  Each move has its own idempotency key. If another host already made a move, this host leaves the delegation alone, so two hosts never send the same message twice.
- **A lost reply.** Suppose the host finds a delegation still `Sending` after a restart, or the reply to the first message is lost. Whether the agent received the message is then unknown.
  - The message is sent again only when the agents file sets `"recognisesDuplicates": true` for that agent. It goes under the same message id, so the agent starts one task.
  - Otherwise the delegation is `Held` with its reason and is never sent again.
- **Following.** The host calls `GetTask` each time a durable `wake` timer fires (`a2a-poll:{n}:{k}`, every `pollSeconds`, default 15). It stops at `COMPLETED`, `FAILED`, `CANCELED` or `REJECTED`. When the `a2a-limit:{n}` timer fires (`timeLimitMinutes`, default 60), the host calls `CancelTask` and the delegation fails.
- **Errors.** Each of these ends the delegation with a recorded reason:
  - the agent refuses, or sends a JSON-RPC error or an unusable answer;
  - the task is `FAILED` or `REJECTED`;
  - the task asks for input or authorization (`INPUT_REQUIRED`, `AUTH_REQUIRED`): it is cancelled first, because AgentOS never answers;
  - the agent cannot be reached while its task is followed.

  The key is read from its environment variable only when it is sent. It is removed from any error text an agent returns before that text is recorded.
- **Gateway.** `IAgentGateway` gains `GetTaskAsync` and `CancelTaskAsync` (JSON-RPC `GetTask` and `CancelTask`, `params: {"id": ...}`). `AgentGatewayException.Definite` tells "the agent answered" apart from "it may or may not have received it".
- **Storage.** Migration `0027_external_delegation_progress.sql` adds `task_id`, `task_state` and `reason` and widens the status check. It is applied when `task_id` is missing.
- **Not in this slice.** The work item does not yet use the result, and a direct reply's text is not kept: both belong to the next slice, AOS-W-A2A-RESULT-CHECKING-V2. There are no push notifications and no streaming. Nothing in a running application issues `DelegateExternal` yet.
