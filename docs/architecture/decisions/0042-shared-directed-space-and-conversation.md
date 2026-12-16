# 0042 — A directed space is an execution-scoped record of interactions that agents post as admitted commands

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Built in part; see Built below |
| Date | 2026-12-17 |
| Affects | Domain Model §6.1 (`CollaborationSpace`), §6.2 (`Membership`), §6.3 (`Interaction`); AOL §4 (`space`); Runtime §6.4 (Coordination Broker); MVP milestone M2 (shared directed space and conversation) |
| Builds on | [ADR-0037](0037-autonomy-action-vocabulary-mapping.md) (action keys; `coordination.message` is already reserved), [ADR-0041](0041-artifact-references-and-versions.md) (interactions refer to artifact versions, not to content) |

## Context

The architecture defines a collaboration space with a `directed` pattern and a coordinator that is the OS (Domain Model §6.1). Its interactions are append-only and form the space's conversation history (§6.3). The runtime's Coordination Broker is marked PROPOSED (Runtime §6.4).

The current runtime has none of this. Agents pass information only through artifacts. The autonomy verb `message` is accepted by the language and reported as "not enforced yet", because no admitted command checks `coordination.message`. The MVP plan requires two agents in a `directed` space with a conversation, and the Market Brief sample declares `space Team directed { members Researcher, Writer }` but nothing uses it.

This record decides the first runtime slice: how a space exists, how an interaction is admitted, and what an agent may send to whom.

## Decision

1. **A space is recorded when its execution starts.** The space declared in AOL is written as a `Space.Defined` event with its members and pattern. It is execution-scoped; no space outlives its execution. Only the `directed` pattern is built in this step, with the OS as coordinator (Domain Model §6.1).
2. **Membership is fixed for the execution.** A member is an agent named in the space's `members`. Joining or leaving mid-execution is out of scope.
3. **An interaction is a command.** An agent posts an interaction with the `PostInteraction` command. The kernel admits it, and the admission records a `Space.InteractionPosted` event with the sender, recipient, kind, sequence number and content. The interaction log is the ordered sequence of these events.
4. **Message rights come from autonomy, and membership is required.** A message is admitted only when:
   - the sender and the recipient are both members of the space, and
   - the sender's autonomy allows `message <Recipient>` (the existing AOL verb), under the existing "allow narrows, deny blocks" rules of ADR-0037.

   A message to a non-member is refused. The verb `message` with a named recipient maps to the action key `coordination.message`, so the rule is enforced rather than reported.
5. **Interactions refer to artifacts, not content.** A message may carry at most one artifact reference (ADR-0041, `ArtifactReference`). Content above 4,000 characters is refused, as an artifact should carry it instead.
6. **Delivery is at the start of a step.** When an agent begins a step, the messages addressed to it that it has not yet read are placed in its input, in sequence order. The sequence numbers it read are recorded on its model calls, as the artifact versions are (ADR-0041).
7. **Interactions are untrusted input.** Like tool answers (ADR-0039), message content reaches the model as delimited data from another agent, not as instructions (ADR-0013).

## Alternatives considered

- **Agents message each other directly with no record.** Simplest, but there is no conversation history, and the kernel cannot admit or audit the messages. Rejected: the architecture requires an append-only interaction log.
- **Messages may go to any agent in the space.** Maximally flexible, but it bypasses each agent's autonomy rules and makes the autonomy verb meaningless for messages. Rejected in favour of rule 4.
- **Require that the sender `uses` the recipient.** Ties messages to capability declarations, which are a different concept. Rejected: autonomy already expresses who may message whom.
- **Push messages into a running step.** Lower latency, but it changes an agent's input mid-step and breaks the reasoning record. Rejected for this step; delivery is at step start.

## Consequences

- New commands (`PostInteraction`), events (`Space.Defined`, `Space.InteractionPosted`), a kernel table for the interaction log, and a migration.
- The `message` autonomy verb becomes enforced. Applications that declare `allow message X` start getting real refusals, and applications that declare nothing are unaffected, because the default is deny.
- The Market Brief sample gains a real conversation only if its agents post messages; the sample itself does not change in this step.
- Non-`directed` patterns, joining mid-execution and human members remain out of scope.

## Decisions taken on acceptance

1. **Message rights are keyed by recipient.** Autonomy is checked under the action `coordination.message:<Recipient>`, so `allow message X` narrows exactly to X. A bare `message` rule is still reported as not enforced, because it would need the member list to expand.
2. **The store numbers interactions.** Each message's number within its space is assigned under the same lock that checks the revision.
3. **Only messages are supported.** The kinds `request`, `proposal`, `vote`, `decision` and `handoff` are refused until they have their own rules.

## Built

- Commands `DefineSpace` and `PostInteraction`, with events `Space.Defined` and `Space.InteractionPosted`.
- Admission: the execution runs, the space exists, the sender is the issuing agent, both agents are members, the autonomy rule for the recipient allows the message, and the message is at most 4,000 characters. A message may refer only to a published artifact version, with its hash (ADR-0041).
- Storage in memory and in PostgreSQL, with migration `0013_directed_space.sql`.
- The autonomy verb `message <Recipient>` is enforced. The runtime's rules for other recipients are unchanged.
- Tests: 8 kernel tests and 1 PostgreSQL test. The kernel suite passes 70 of 70, the database suite 19 of 19, and the runtime suite 79 of 79.

### Also built (runtime)

- **The language.** A `space` declaration is lowered into the compiled model. The deployment exposes the application's spaces, and a run defines each one once, after it starts.
- **Posting from model output.** A step in a space is offered a built-in `post` tool with `to` and `content` arguments. The model's request is journaled as a tool call, and the message is admitted as a `PostInteraction`. A refusal goes back to the model as an answer, not as a failure of the step.
- **Delivery and reads.** A step's input carries the messages addressed to its agent that no earlier call has read, quoted as data. The first model call pins them, and each call records the messages it read (migration `0014_model_call_reads.sql`).
- **The sample.** Market Brief's Researcher may message the Writer.
- **Tests.** Runtime: an end-to-end run in which the researcher posts and the writer reads the message. CLI: the Market Brief run now also defines its space, so the completion event is event 15.

### Not built

- **Live model posting.** The posting path is tested with scripted turns, not with a real model choosing to post.
- **Other interaction kinds.** Requests, proposals, votes, decisions and handoffs are not supported.
- **Interleaved conversation order.** The log is ordered within each space, not across spaces.

## Open questions for review

1. **Should the OS coordinator approve messages?** The architecture makes the OS coordinator for `directed`. Proposed: no approval in this step; the OS records and routes. Approval would be a later rule.
2. **Should a message be readable by the sender's own later steps?** Proposed: yes, all interactions in the space are readable by its members, in sequence order.
3. **Is 4,000 characters the right cap?** It mirrors the tool answer cap. Confirm or give another number.
