# 0056 — A running execution can wait for a person: a command that needs approval is parked until a person decides, and an agent may ask a person a question

| Field | Value |
|---|---|
| Status | Proposed (2026-12-22). The owner agreed the design and the answers to its four questions on 2026-12-22; a person accepts it in DevWeave. Questions to people: first slice built (2026-12-23, AOS-W-ASK-A-PERSON-TOOL). Approvals: not built |
| Date | 2026-12-22 |
| Amended by | [ADR-0064](0064-rules-and-approval-for-one-tool-call.md) (accepted 2026-12-30, built for local runs): an approver sees the arguments of a tool call, and a decision or a passed deadline wakes the waiting step durably |
| Affects | Runtime §4.1 stage 9 (approval routing) and open question Q9; Domain Model §11.4 (Approval), §13 (`RequestApproval`, `Decide`); AOL §4 autonomy and policy rules; ADR-0037 action vocabulary |
| Builds on | [ADR-0004](0004-admission-of-all-state-changes.md) (every change is admitted), [ADR-0034](0034-human-review-resource-pools.md) (people are governed resources; never approve by default), [ADR-0039](0039-tool-gateway-and-capability-invocation.md) (tool rounds), [ADR-0046](0046-authenticating-api-callers.md) (callers, roles), [ADR-0050](0050-durable-timers.md) (durable timers) |
| Requirement | None yet. Proposed with this ADR: approvals (`AOS-REQ-APPROVALS`) and questions to people (`AOS-REQ-ASK-A-PERSON`). Asked for by the owner on 2026-12-22, for interactive applications such as a console coding agent |

## Context

AgentOS runs an application from its input to its end with no person involved. That suits a brief or a review. It does not suit an application a person works with, such as a coding agent: it must ask before it changes files or runs a command, and it must be able to ask what the person meant.

Most of the design already exists, unbuilt:

- AOL parses `require approval` in autonomy and policy rules, and the kernel resolves it. Admission then refuses the command with "This action requires approval, which is not routed yet."
- Runtime §4.1 stage 9 says a command that needs approval is **parked**, `Approval.Requested` is emitted, and the command is admitted again from stage 4 once approved.
- Domain Model §11.4 says a pending approval suspends only the work that depends on it.
- ADR-0034 says an unanswered request never turns into an approval.

Not yet decided: how a parked command is stored and resumed, who may decide, how a person sees and answers a request, what happens when no one answers, and how an agent asks a person a question. Runtime Q9 leaves the person's side to a later design. Without these, no application can have a person in the loop.

## Decision

### Approvals

1. **A parked command is kernel state.** When autonomy, policy or budget returns `require-approval`, the kernel stores the whole command and emits `Approval.Requested` in one commit. The record holds:
   - an approval id;
   - the command and its SHA-256;
   - the stage and the rule that asked for approval;
   - the role that may decide;
   - the deadline.

   Nothing in the command takes effect, and nothing is reserved from a budget.
2. **Only the dependent work waits** (Domain Model §11.4). The step that issued the command waits; other open work items of the execution go on.
3. **A person decides with an admitted command, `DecideApproval`.** It carries the approval id, approve or refuse, and an optional reason. It passes admission like any command:
   - The issuer needs the action `approval.decide`.
   - The issuer must hold the role the request names. The role comes from `requires role` in the application, bound to people through the access registry (ADR-0046).
   - An agent can never decide, so no agent can approve its own request.
   - A second decision on the same request is refused (`approval-decided`). A repeated `DecideApproval` with the same idempotency key returns the first result.
4. **Approving re-admits the parked command from stage 4**, exactly as stored (Runtime §4.2): permission, state, autonomy, policy and budget are checked again, because they may have changed while it waited.
   - The approval satisfies only the rule that asked for it, and only for that command's hash. It never approves a similar command later.
   - If the re-check refuses the command, it is refused as usual, and the approval is marked used.
5. **Refusing ends the parked command** with `CommandRejected`, rule `approval-refused`, carrying the person's reason. The agent reads it like any refusal and can choose another way (Runtime §4.2, "explainable").
6. **A deadline is a durable timer** (ADR-0050). The request's deadline comes from the rule (`require approval ... within 30m`) or a deployment default: 24 hours for an approval, 1 hour for a question. When it fires, the request ends as `expired` and the command is refused with rule `approval-expired`. It is **never approved by default** (ADR-0034, point 5).
7. **A deployment that cannot be approved is refused.** If a `require approval` rule names a role that the access registry binds to no one, the deployment fails, naming the rule and the role. A request no one may answer is never created.

### Questions to people

8. **An agent asks a person through a built-in tool, `ask_person`.** It is offered to the model like any other tool (ADR-0039), with arguments `question` and optional `choices`. Calling it is admitted under a new action, `human.ask`, which AOL writes as `allow ask by role <role>` (or `require approval ask`, or `deny ask`). Default deny applies: an agent with no rule cannot ask.
9. **A question is kernel state, like an approval.** The record holds:
   - a question id;
   - the work item;
   - the question text and its choices;
   - the role that may answer;
   - the deadline.

   It emits `Question.Asked`. The tool round waits, as it waits for any tool answer.
10. **A person answers with an admitted command, `AnswerQuestion`,** checked like `DecideApproval`: the action is `human.answer`, the issuer must hold the role, and only one answer is accepted. The answer becomes the tool's result in the same tool round.
11. **The answer is data, not instructions.** It reaches the model inside a delimited segment that says it is a person's answer, the same way remediation feedback is delivered (ADR-0032). A long answer is cut to a set limit, and the cut is noted.
12. **An unanswered question expires** on its durable timer. The tool returns "no answer", and the agent continues or fails as its application says. Nothing is assumed.

### How a person sees and answers

13. **The API is the port; no client is special.** Requests and questions appear in the execution's event stream (`Approval.Requested`, `Question.Asked`). New endpoints:
    - `GET /v1/approvals?state=pending` and `GET /v1/questions?state=pending` list the open requests the caller may decide;
    - `POST /v1/approvals/{id}/decision` decides an approval;
    - `POST /v1/questions/{id}/answer` answers a question.

    The .NET client SDK gains matching methods, and `aos` gains `aos approvals`, `aos approve`, `aos refuse` and `aos answer`. A console app, Studio, or a chat integration later are each just clients of the same API.
14. **What is shown depends on who looks** (ADR-0034, point 4). An approval shows the action, the target and the command's arguments. A question shows its text and choices. Both are shown only to callers who hold the role and whose access covers the execution. A caller who may not decide learns nothing, not even that the request exists.
15. **Every request and decision is explained.** The Explain API (`/v1/executions/{id}/explanation`) lists, for a step:
    - each request;
    - who decided it, and when;
    - the reason;
    - whether the re-admitted command passed.

## Alternatives considered

- **Approve at the API before the command is issued** (the client asks the person, then submits). Simple, but the kernel would not know a person was asked. The rule would not be enforced, and a client could skip it. Rejected: it breaks ADR-0004.
- **Approve "always" for the rest of an execution.** Fewer prompts for a coding agent, but one approval would cover commands the person never saw. Not in this decision. A narrower form, approval for the same action on the same target, is open question 1.
- **Questions as messages in a directed space (ADR-0042).** It reuses a mechanism, but a person is not a member of a space, and a message has no waiting tool round or deadline. Rejected.
- **Ask a person through an outside channel (email, chat) directly from the kernel.** Notifications are a separate concern. The kernel records the request, and clients deliver it.

## Consequences

- `require approval` starts to work everywhere it is already parsed. Applications that used it only as documentation will now wait for people. Their deployments need a role bound to someone, and are refused otherwise (point 7).
- An execution can stay open for a long time while it waits. Executions that are waiting must cost nothing to hold. Resumption is triggered by the decision or the timer, never by polling.
- The money budget is unaffected while a command is parked: nothing is reserved until it is re-admitted. Time spent waiting for people is not yet a budget dimension; ADR-0034's review-time budget is a later step.
- New kernel state and tables:
  - `kernel.approval` and `kernel.question`, in new migrations;
  - new commands `DecideApproval` and `AnswerQuestion`;
  - new actions `approval.decide`, `human.ask` and `human.answer`;
  - new events `Approval.Requested`, `Approval.Decided`, `Question.Asked` and `Question.Answered`.
- ADR-0037 gains one AOL verb, `ask`, mapped one-to-one onto `human.ask`. No other language change.
- This answers part of Runtime Q9: the runtime surface is the API and its events. How each client presents them is still open.
- Streaming model output and a sandbox for running tests are also needed for a coding agent. They are separate decisions.

## Questions answered before acceptance

The owner agreed these on 2026-12-22.

1. **Approval scope.** An approval covers only the one command it was asked for. Covering the same action on the same target for the rest of an execution may be added later, as an explicit choice the person makes, recorded on the approval.
2. **Default deadline.** When a rule gives no `within`, an approval expires after 24 hours and a question after 1 hour. Both are deployment settings.
3. **Names.** The AOL verb is `ask`, and the action key is `human.ask`.
4. **Who may answer a question.** The agent's rule names the role, as in `allow ask by role developer`. A rule without `by role` is refused by the compiler.

## Acceptance criteria for the build

Approvals (`AOS-REQ-APPROVALS`):

- **AC-1** Given an agent whose rule is `require approval` for an action, when it issues that action, then nothing takes effect, an approval request naming the rule and the role is recorded, and only the issuing step waits.
- **AC-2** Given a pending approval, when a person holding the role approves it, then the stored command is admitted again from the permission stage and takes effect if it still passes.
- **AC-3** Given a pending approval, when it is refused, or its deadline passes with no decision, then the command is refused with `approval-refused` or `approval-expired`, and it is never applied.
- **AC-4** Given a pending approval, when an agent, a person without the role, or a second decider tries to decide it, then the decision is refused and the first stands.
- **AC-5** Given a host that stops while an approval is pending, when it starts again, then the request, its deadline and the parked command are still there, and a decision resumes it once.
- **AC-6** Given a `require approval` rule whose role is bound to no one, when the application is deployed, then deployment fails, naming the rule and the role.

Questions (`AOS-REQ-ASK-A-PERSON`):

- **AC-7** Given an agent allowed to ask, when its model calls `ask_person`, then a question is recorded and the tool round waits. When a person holding the role answers, then the answer is the tool's result, delivered to the model as delimited data.
- **AC-8** Given an agent with no `ask` rule, when its model calls `ask_person`, then the call is refused at the autonomy stage and no question is recorded.
- **AC-9** Given an unanswered question, when its deadline passes, then the tool returns "no answer" and the agent continues as its application says.

Both:

- **AC-10** Given pending requests, when a caller lists them through the API or `aos`, then the caller sees only the requests it may decide, and the event stream shows each request and decision.

## First slice: asking a person (AOS-W-ASK-A-PERSON-TOOL)

Built on 2026-12-23. It covers AC-1, AC-2, AC-4 and AC-5 of `AOS-REQ-ASK-A-PERSON` (AC-7 and AC-8 above), in the language, the kernel and the in-memory store.

- **AOL.** `ask` resolves to `human.ask` in the ADR-0037 table. `allow ask by role <role>` installs an autonomy constraint that carries the role. The checker refuses an `allow ask` without `by role <role>`, naming the rule (AOL3032), and so does any other qualifier after `ask`. `deny ask` and `require approval ask` need no role. A deployment that is given an `allow ask` without a role anyway (from a lowered module) reports it and installs nothing.
- **Commands.** `AskQuestion` (work item, call key, question, optional choices) is admitted under `human.ask`: only the agent working on the open step may ask, once per tool call. The role comes from the agent's rule, never from the payload, so a model cannot choose who answers. `AnswerQuestion` (question id, answer) is admitted under `human.answer`, which a deployment grants its declared callers. The issuer must be a person bound to the role in the access registry; a role held only through a group does not count yet, because a command's issuer carries no groups. An unknown question and a role not held are refused alike (`question-not-answerable`), so a caller without the role learns nothing. A second answer is refused (`question-answered`). Limits: 2,000 characters for a question, 10 choices of up to 200 characters, 16,000 for an answer.
- **State and events.** A `Question` (id `question-<n>`, work item, call key, asker, text, choices, role, answer, answerer) is kept on the execution. `Question.Asked` names the question, the asker and the role. `Question.Answered` names the answerer and the answer's length, not its text, because the event stream is read more widely than the role (decision 14).
- **Tool round.** The tool is offered when the agent's autonomy allows `human.ask`. A model that calls `ask_person` anyway is still sent through admission, so an agent without an ask rule is refused at the autonomy stage (`default-deny`) and the refusal is the tool's answer. While the question is open, the step returns waiting (`QuestionPending`), the execution stays running, and running it again asks nothing twice. Once answered, the runtime records the answer as the tool's result (`RecordToolAnswer`, which is refused with `question-open` before an answer exists). The model sees it inside an `<untrusted-data>` segment headed as a person's answer, with those tags removed from the answer, cut to 2,000 characters with the cut noted.

Not in this slice: the deadline and "no answer" (AC-9), PostgreSQL storage (the PostgreSQL store refuses the new commits as unknown, so an application with an ask rule runs in memory only for now), a host that resumes a waiting step when the answer arrives, and the API, SDK and `aos` answer commands (AC-10).
