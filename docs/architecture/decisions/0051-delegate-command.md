# 0051 — An agent delegates an open work item to a member of its collaboration space through an admitted `Delegate` command, bounded by its delegation depth and never widening authority

| Field | Value |
|---|---|
| Status | Accepted (2026-12-19), except open question 2, which stays open. Being built |
| Date | 2026-12-19 |
| Affects | Domain Model §4.3 (AutonomyBoundary, "may delegate to members of the same collaboration space"), §6.4 (Delegation, LOCKED under ADR-0005), §13 (`Delegate` → `Delegation.Accepted`); Runtime §4.4 (autonomy action keys, RT-14); AOL §2 (`allow delegate`, `deny delegate`); ADR-0037 item 4 |
| Builds on | [ADR-0005](0005-default-deny-and-non-widening-delegation.md) (default deny; non-widening; smallest limit wins), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (durable journal), [ADR-0037](0037-autonomy-action-vocabulary-mapping.md) (`delegate` → `coordination.delegate`), [ADR-0042](0042-shared-directed-space-and-conversation.md) (collaboration space), [ADR-0043](0043-agent-proposed-work-splits.md) (the admitted-command pattern and depth from the autonomy constraint) |
| Requirement | DevWeave `AOS-REQ-ENFORCE-AUTONOMY-VERBS` (its `delegate` rule). Work item to follow: AOS-W-DELEGATE-COMMAND (not yet proposed in DevWeave) |

## Context

`delegate` is accepted by the compiler but not enforced. `AutonomyActions.cs` maps it to `coordination.delegate` with `VerbEnforcement.NotYet`, and a deployment with `deny delegate` warns because no command exists to stop (ADR-0037 item 4). `CommandEnvelope.cs` has no delegation command. The DevWeave item that claims delegation is complete (AOS-W-DELEGATE-AND-AGENT-SPEND) says in its own description that no delegation command exists.

The spec already fixes the main rules. A delegation transfers responsibility for a work item (DM §6.4). The delegatee's authority for that work is a subset of the delegator's, the depth is bounded by the delegator's autonomy boundary, and the chain is recorded (DM-06). A delegation may reach only members of the same collaboration space (DM §4.3, PROPOSED). The work-split command (ADR-0043) is the closest pattern.

## Decision

1. **The command.** An agent issues `Delegate` with origin `agent`. It is admitted under `coordination.delegate`. Its payload names the work item (the issuer's own open item), the delegatee agent, the handoff inputs and the chain so far. Handoff inputs are artifact references (ADR-0041) only. No conversation or working memory is passed.
2. **Same space.** The delegatee must be a member of the delegator's collaboration space (ADR-0042). Otherwise admission refuses with `delegate-outside-space`.
3. **Non-widening authority.** Admission checks that every action the delegatee's grants and autonomy allow on the item is also allowed to the delegator for that item. Otherwise it refuses with `widens-authority` (ADR-0005).
4. **Default deny and depth.** `allow delegate depth <= N` installs a constraint with limit N. With no rule, or with `deny delegate`, admission refuses at the autonomy stage (`delegate-denied`). A bare `allow delegate` without a depth is not installed, and the deployment warns, as for splits (ADR-0043 point 4). Depth counts links in the chain. Where several limits apply, the smallest wins (ADR-0005).
5. **Handshake.** The spec names only `Delegate` → `Delegation.Accepted` (DM §13, PROPOSED). Accepted: `Delegate` records a proposal (`Delegation.Proposed`), and the delegation takes effect only when the delegatee issues `AcceptDelegation` (`Delegation.Accepted`). Until then the item stays with the delegator. The delegatee can refuse work it was not built for. The two-command form changes the DM §13 catalog, which must be updated with this ADR.
6. **Journal and chain.** Every action taken under a delegated item names the acting agent and the chain (DM §6.4). Chains are stored in a new kernel table, keyed by execution and work item. The migration number is set at build time, after the highest number on the branch that merges first.
7. **Deployment.** Once enforced, the `deny delegate` warning is removed (ADR-0037 item 4). `allow delegate` without a depth stays a warning.
8. **Out of scope.** Per-agent spend limits (`allow spend <= N`) and any other part of AOS-W-DELEGATE-AND-AGENT-SPEND stay in their own item.

## Alternatives considered

- **Immediate transfer, no handshake.** Simpler, but the delegatee cannot refuse work. Rejected unless the decision owner decides the handshake is not needed.
- **Delegate to any agent in the application.** Rejected: DM §4.3 limits delegation to the space.
- **Reuse the split command.** Rejected. A split creates items the parent joins. A delegation hands over responsibility and is not joined back.

## Acceptance criteria for the build

- **AC-1** Given an agent allowed to delegate, when it delegates an open item it owns to a space member, then the delegation is journaled and takes effect when the member accepts (rule 5).
- **AC-2** Given `deny delegate` or no rule, when the agent delegates, then admission refuses it at the autonomy stage and nothing changes.
- **AC-3** Given a delegatee outside the space, when the agent delegates to it, then admission refuses with `delegate-outside-space` and nothing is recorded.
- **AC-4** Given a delegatee whose grants exceed the delegator's on the item, when the agent delegates, then admission refuses with `widens-authority`.
- **AC-5** Given a chain deeper than the smallest limit along it, when a link is added, then admission refuses with `delegate-too-deep` and records the refusal.
- **AC-6** Given a host that stops after an acceptance is committed, when it restarts, then the acceptance is not recorded a second time.

## Consequences

- `deny delegate` becomes enforced. AOS-W-DELEGATE-AND-AGENT-SPEND's delegate part can then be checked against AC-2 and AC-4.
- **Conflict with the A2A gateway.** AOS-ADR-A2A-GATEWAY hands work to an external agent under `coordination.delegate`. An external agent is not a member of the space, so rule 2 would refuse it. This is open question 2 below.

## Open questions for acceptance

1. **Handshake (rule 5).** Accepted 2026-12-19: two commands, `Delegation.Proposed` and `Delegation.Accepted`.
2. **External agents.** *Still open.* An A2A agent is outside the space. Does it get its own command, or does the same-space rule exempt the gateway? No recommendation was given, and the A2A ADR still assumes `coordination.delegate`. The A2A outbound work waits for this answer.
3. **Depth.** Accepted 2026-12-19: depth counts links in one chain.

## Implementation notes (build, 2026-12-19)

Where the decision text left room, the build chose as follows. The decision owner should confirm or change each one.

- **Chain.** The payload carries no chain. The chain so far is read from the journal (`Delegation` links of the work item), so a caller cannot send a chain that disagrees with it. Rule 1 names the chain in the payload; this departs from that wording.
- **Space.** The payload does not name a space. A delegation is admitted when the delegator and the delegatee belong to at least one common collaboration space (rule 2 read as "a space both are in").
- **Acceptance.** `AcceptDelegation` is autonomy-checked under `coordination.delegate` like any agent command, so the delegatee needs an `allow delegate` rule to take delegated work (default deny). Acceptance checks the space and authority rules again against the delegator of the proposal.
- **Authority.** Non-widening compares grants by action and resource, and autonomy by action. A delegatee's depth for an action must not exceed the delegator's. A delegatee with an allow and no depth, where the delegator has a depth, counts as wider. The comparison errs toward refusal.
- **Depth.** A new link is bounded by the smallest depth among its delegator's `allow delegate depth` and each earlier delegator's in the chain.
- **Refusal names.** Autonomy refusals of a delegation: `delegate-denied`, `delegate-too-deep`, `delegate-outside-space`, `widens-authority`. Autonomy refusal of an acceptance: `delegate-denied`. State refusals: `delegate-not-open`, `delegate-not-assignee`, `delegate-to-self`, `delegation-pending`, `handoff-not-artifact`, `delegation-not-proposed`, `accept-not-delegatee`.
- **Storage.** Migration `0021_delegations.sql` creates `kernel.delegation`. Migrations are never renumbered once merged, so if another branch takes 0021 first, this one renumbers before it merges.
- **Not in this change.** No agent tool issues `Delegate` yet, and the runtime does not run delegated work beyond the change of step agent. Open question 2 (external A2A agents) stays open.
