# 0047 — Reactions are dispatched from the execution's ordered event log, once per event, as admitted application commands

| Field | Value |
|---|---|
| Status | Proposed (implementation drafted on `feat/reactions-runtime` for review) |
| Date | 2026-12-18 |
| Affects | AOL §8 (`on` reactions, AOL-07); Runtime §5 (Event Fabric, reaction dispatcher, RT-03); Domain Model §12.4 (idempotency), §13 (commands and events); MVP Definition of Done item 6 |
| Builds on | [ADR-0003](0003-execution-consistency-and-single-owner.md) (atomic state and event commits), [ADR-0004](0004-admission-of-all-state-changes.md) (every state change is admitted), [ADR-0016](0016-event-delivery-guarantees.md) (at-least-once delivery with idempotent consumers), [ADR-0029](0029-adaptive-changes-at-step-boundaries.md) (profile switches at step boundaries), [ADR-0035](0035-expression-language-cel.md) (AgentOS-owned CEL evaluator), [ADR-0037](0037-autonomy-action-vocabulary-mapping.md) (admission action keys) |
| Work item | DevWeave `AOS-W-REACTIONS-RUNTIME` (requirement `AOS-REQ-REACTIONS-RUNTIME`, AC-1 to AC-5) |

## Context

An AOL application declares reactive rules of the form `on <EventType> [where <expr>] { <command>* }` (AOL §8). Reactions may never mutate state directly: they issue commands with origin `application` that pass admission like any other command (AOL-07, ADR-0004). Event delivery is at-least-once, so each command's idempotency key is derived from the reaction's identity, the statement's position in the reaction, and the triggering event's ID (AOL §8.3, ADR-0016).

Today the runtime handles only one hard-coded case:

- `Deployment.ReactionsOf` accepts only `on Budget.ThresholdReached` (with either no guard or the literal text `event.scope == execution`) containing `switch <Agent> to profile <Profile>`, and reports every other reaction as "not run yet".
- `LocalWorkRunner.ReactAsync` does not read the event log. It submits `SwitchAgentProfile` directly under a per-execution key (`switch-<Agent>-<Profile>`), not keyed by reaction, statement position, and event ID.
- `AgentOS.EventFabric` contains only `PlaceholderMarker.cs`.

What must be decided now is how reactions are compiled, matched, guarded, and dispatched from the execution's ordered event log in the MVP, without pulling infrastructure dependencies into the core libraries or blocking a later outbox relay.

## Decision

1. **The reaction dispatcher lives in `AgentOS.EventFabric`.** `AgentOS.EventFabric` replaces its placeholder with the reaction compiler, guard compiler, and `ReactionDispatcher`. It depends only on `AgentOS.Abstractions`, `AgentOS.Kernel`, and `AgentOS.Language` (no database or web framework packages, ADR-0017). It reads committed events through `AdmissionPipeline.ExecutionEventsAsync` (backed by `IExecutionStore`), so the execution's event stream remains the single record of truth (Runtime §3.4).
2. **In-process boundary dispatch now; outbox relay later.** In the single-host runner, `LocalWorkRunner` drives `ReactionDispatcher` over the execution's ordered event stream at lifecycle and step boundaries: after `StartExecution` (and space definitions), after each work item completes (once any newly crossed `Budget.ThresholdReached` has been recorded), and after execution completion or failure. A future outbox relay (Runtime §3.4) feeds events to the same dispatcher and the same idempotency keys without changing reaction semantics.
3. **Event matching follows AOL §8.1.** A compiled reaction matches an event either by exact type (`Budget.ThresholdReached`) or by family wildcard (`Budget.*` matches any event type starting with `Budget.`).
4. **Guards use AgentOS's own CEL evaluator and fail closed.** A reaction's `where` clause is parsed and statically validated at deployment time using `AgentOS.Language` (`Parser` and `Evaluator`, ADR-0035).
   - The runtime binds `event` (a map of the event's `PayloadJson` properties plus envelope fields `id`, `type`, `sequence`, `executionId`, `tenant`, `actor`, and `subject`) and bare `execution` (the scope constant `"execution"`, matching `Budget.ThresholdReached` and `MarketBrief.aol`).
   - Built-in CEL functions (`size`, `contains`, `startsWith`, `endsWith`, `sum`, `min`, `max`, `distinct`) and macros (`all`, `exists`, `exists_one`, `filter`, `map`) are allowed.
   - Any guard with a parse error, an unbound free identifier (such as `config` or `budget` until those bindings exist), member access on `execution`, or an unsupported function is reported as a deployment warning and compiled as unmatchable: it always evaluates to `false` and is never treated as `true`.
   - At runtime, any `EvaluationException` (for example reading a field absent from a given event's payload) or non-boolean result also evaluates to `false`.
5. **Idempotency key and causality.** Each compiled reaction gets a deterministic ID derived from the SHA-256 hash of its canonical definition (plus occurrence ordinal when an application declares identical reactions). Each command retains its 1-based position in the original reaction body, including positions occupied by unbuilt commands, so enabling a command later never shifts another statement's key. The idempotency key is:
   `reaction:<reactionId>:stmt:<position>:event:<eventId>`
   and `CommandEnvelope.CausationId` is `<eventId>`. Delivering the same event twice — directly or on a resumed execution replaying from sequence 0 — hits admission stage 2 (Deduplication) and has at most one effect.
6. **Principal, grants, and policy.** Every reaction command is issued as `application:<ApplicationName>` with `CommandOrigin.Application` (`Deployment.Reactor`). Deployment grants the reactor only the actions reactions can issue (`agent.switch-profile` and `execution.cancel`). `switch` is added to `AutonomyActions` alongside `cancel` (ADR-0037), so an application `policy` can deny either command from AOL source. A refused command is recorded by admission and does not abort reaction dispatch.
7. **Supported commands vs. deployment warnings.** `switch <Agent> to profile <Profile>` (`SwitchAgentProfile`) and execution-level `cancel` / `cancel execution` (`CancelExecution`) are executed by the dispatcher. Every other parsed reaction command (`notify`, `activate`, `assign`, `request revision`, `suspend`, `resume`, `reoptimize`, and `cancel <workItem>`) is reported at deployment **by name** with the missing runtime capability; runnable commands in the same reaction still run.
8. **Bounded reaction chains.** Commands admitted by a reaction append their own events to the execution stream. The dispatcher drains newly appended events in sequence order until none remain, capped at 64 non-duplicate commands per dispatch pass (`ReactionDispatcher.DefaultMaxCommandsPerDispatch`) so runtime reaction cycles are bounded (AOL §8.3).

## Alternatives considered

- **Build a PostgreSQL LISTEN/NOTIFY outbox relay and consumer-cursor table first.** Deferred: single-host execution already reads the execution's ordered event stream atomically through `IExecutionStore`, and kernel idempotency keys already guarantee at-most-once effect across restarts without a cursor table. Adding an outbox relay later reuses `ReactionDispatcher` unchanged.
- **Keep a hard-coded parser for `event.scope == execution` and ignore CEL.** Rejected: AC-4 requires evaluating real guards (true and false) over events and failing closed on guards the runtime cannot evaluate, and AgentOS already owns a tested CEL evaluator (ADR-0035).
- **Use a sequence-based idempotency key (`reaction:<id>:seq:<n>`).** Rejected: AOL §8.3 and AC-2 explicitly specify the reaction's ID, the statement's position, and the event's ID.
- **Let un-evaluable guards throw at runtime or default to `true`.** Rejected: silently defaulting to `true` would fire unintended commands; failing closed and reporting at deployment matches AgentOS's explicit-gap rule.

## Consequences

- `AgentOS.EventFabric` becomes a real project with zero infrastructure references.
- Any AOL reaction (`on <Event>` or `on <Family>.*`, with or without a `where` guard) runs through one general dispatcher, not a special case for `Budget.ThresholdReached`.
- Deployments no longer emit blanket `reaction 'on ...' is not run yet` warnings; they warn only for un-evaluable guards, `Budget.ThresholdReached` without `warn at`, and specific reaction commands whose subsystem does not exist yet.
- Re-delivering an event or resuming an execution never repeats a reaction's effect.
- Adding future reaction commands (`notify`, `suspend`, `resume`, `activate`, `assign`, `request revision`, `reoptimize`) means adding their kernel command, reactor grant, and a single case in `ReactionCompiler` + `ReactionDispatcher`.

## Open questions for review

1. Is dispatching synchronously from the execution's ordered event stream at lifecycle/step boundaries the right MVP mechanism, with an outbox relay feeding the same dispatcher later? Proposed: yes.
2. Should `where` guards bind `event` (payload + envelope metadata) and bare `execution` (`"execution"`) now, reporting any other identifier (such as `config` or `execution.<field>`) at deployment and failing closed? Proposed: yes.
3. Should this slice execute `switch` and execution-level `cancel`, and report every other reaction command (`notify`, `activate`, `assign`, `request revision`, `suspend`, `resume`, `reoptimize`, `cancel <workItem>`) by name at deployment? Proposed: yes.
4. Is `reaction:<reactionId>:stmt:<position>:event:<eventId>` (with a deterministic content-hash reaction ID and 1-based original statement position) the right idempotency key format? Proposed: yes.
5. Is 64 non-duplicate commands per dispatch pass a reasonable initial cycle bound? Proposed: yes.
