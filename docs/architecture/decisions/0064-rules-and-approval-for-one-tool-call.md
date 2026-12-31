# 0064 — A rule can name one tool, and a person approves exactly the tool call that is sent

| Field | Value |
|---|---|
| Status | Accepted (2026-12-30), with the answers under "Questions decided". The first two of the three build items are built: see "Built so far". AOS-W-SERVER-TOOLS stays on hold until the owner accepts its risk and lifts the hold |
| Date | 2026-12-30 |
| Affects | AOL §4.2 (`call <Capability>` in autonomy and policy); Runtime §9.3 (Tool Gateway), §10.3; Domain Model §11.4 (approval), §13 (commands and events) |
| Amends | [ADR-0039](0039-tool-gateway-and-capability-invocation.md): what an admitted call carries, when it is marked as sent, who records its answer, and the key a tool receives. [ADR-0056](0056-approvals-and-questions-to-people.md): what an approver sees of a tool call, and how a waiting step wakes up |
| Builds on | [ADR-0005](0005-default-deny-and-non-widening-delegation.md) (the strictest rule wins), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (journal before sending), [ADR-0034](0034-human-review-resource-pools.md) (nothing is approved by default), [ADR-0058](0058-isolated-commands-and-workspace-files.md) (rules and journal marks for one command) |
| DevWeave | AOS-W-TOOL-APPROVAL-DESIGN, for AOS-REQ-APPROVE-ONE-TOOL-CALL |

## Context

An author can write `require approval call IssueRefund by role manager`. It compiles, and it does not protect. Two throwaway runs on 2026-12-30, and a reading of the code at `c6361ba`, showed:

| What happens today | Effect |
|---|---|
| A rule for one tool gives a warning and is not installed | The tool is called without approval. `deny call X` takes the same path |
| `require approval tools` waits, but covers every tool | One risky tool makes every search wait for a person |
| The admitted command holds the tool's name, its effect and a key, and no arguments | The approver is asked "may it call IssueRefund?" and cannot see for whom or how much |
| The journal has two marks: admitted, and answered | After approval, a step that resumes cannot tell "never sent" from "cut off while sending". It holds a write for review, so an approved write is never sent |
| The answer is recorded under the same rule as the call | With `require approval tools`, recording the answer would itself wait for an approval |
| A refused call fails the step | The model never learns that a person said no, or why |
| The key sent to a tool is `tool:<turn>:<request id>`, with no execution in it | Two executions can send the same key. A tool that drops repeated keys would ignore the second refund and look as if it had made it |

The last row is not about approval, but "sent exactly once" cannot be promised while it stands.

ADR-0058 slice 2 already solved most of this for declared commands. This decision reuses its shape and says where it differs.

## Decision

**A tool call is admitted under a key for that one tool, together with the arguments that will be sent. A person approves that stored call. The runtime marks the call before it sends it, and sends only what is stored.**

### 1. How a rule names a tool

| Option | For and against |
|---|---|
| **A. One key for each tool, `capability.invoke:<Tool>`, checked together with `capability.invoke`** | Exact, and the same as `command.run:<Command>` |
| B. Keep one key and add a filter to the rule | Every place that compares keys must learn to read filters. One that forgets widens a rule |

**Choice: A.**

- `allow call X`, `deny call X` and `require approval call X by role R within T` install under `capability.invoke:X`. `tools` stays `capability.invoke`.
- Both sets of rules apply to a call of X. The strictest verdict holds: deny, then require approval, then allow. With no rule, the call is refused.
- `allow call X` alone allows X and no other tool, so it never widens (ADR-0005).
- `deny tools` with `allow call X` still denies X. The deployment warns that the allow has no effect. An author who wants only X writes only `allow call X`, because nothing else is allowed by default.
- When both rules ask for approval, the rule for X names the role, and the shortest deadline among that role's rules holds. This is what commands do.
- Application policy follows the same rules, except that a policy with no rule allows.
- Names are compared exactly, including upper and lower case.
- A tool that is denied is not offered to the model. If the model asks for it anyway, admission refuses it.
- The built-in `post` keeps today's behaviour: its journal entry is checked as a tool named `post`, and the message itself under `message <Recipient>`. `split`, `ask_person` and `run_command` keep their own actions.

### 2. What an admitted call carries

| Option | For and against |
|---|---|
| **A. The arguments themselves, in the command** | What is approved, stored and sent is one text. The approval's hash already covers the whole command |
| B. A hash in the command, and the text beside it | Two things that can come apart. Every reader must check that they match |
| C. Nothing new: look the arguments up in the model's turn | No copy, but the approval then covers a pointer, not the arguments |

**Choice: A.**

- `InvokeCapability` gains `ArgumentsJson`. The runtime reads the model's text once, and writes it back as one plain JSON object. That text is admitted, shown and sent.
- These requests are answered to the model with an error before admission, so a person is never asked about a call that cannot be sent:
  - text that is not a JSON object;
  - an object that names the same member twice, because two readers could then see different values;
  - text longer than 65,536 characters;
  - a tool that the step does not offer, other than one that is hidden because it is denied.
- The text is kept in private execution state: in the parked command while it waits, and in a new column of `kernel.capability_call` once admitted.
- When it sends, the runtime reads the arguments from that journal row, never from the model's turn.
- The approver does not see the tool's address. The operator sets it in the tools file, and the application and the model cannot change it.

### 3. The journal's marks, and resuming

| Option | For and against |
|---|---|
| A. A second journal row for "started", as commands have | Reuses code. But the row shows as a second tool call in an explanation, and its key (`…:started`) can equal the key of a request whose id the model provider chose |
| **B. The same three marks, held on the call's own row** | One row for one call, and no key to collide. It needs a migration, but the arguments need one anyway |

**Choice: B.** The pattern of ADR-0058 is kept, and only its storage differs. The new column `sending` is empty for calls journaled before this change.

A new command, `BeginCapabilityInvocation`, sets the mark in its own commit, before anything leaves. It is accepted once. A second host that tries gets a duplicate and does not send.

| State on resume | A read | A write |
|---|---|---|
| Waiting for a decision | Wait | Wait |
| Admitted, not marked as sending | Mark it and send it | **Mark it and send it** |
| Marked as sending, no answer | Send it again | Hold for review, never send again |
| Answered | Use the answer | Use the answer |

A host can stop after the mark and before the request leaves. That write is then held although nothing was sent. This is the safe side: it cannot be told apart from one that did leave.

**Answers.** `BeginCapabilityInvocation` and `CompleteCapabilityInvocation` are the runtime's own records, checked under `step.record`. An agent can issue neither. The rule for the tool decides whether a call may be made. It must not decide whether an answer that already came back is kept.

**The key a tool receives** becomes a SHA-256 over the execution id, the work item and the call key. That is what ADR-0039 decided on acceptance and the code does not do. Sending the same call again gives the same key, and another execution never does.

### 4. How a step finds its own approved call

| Option | For and against |
|---|---|
| **A. By work item and call key (turn number and request id)** | Points at one request of one recorded turn. Commands do this |
| B. By tool and arguments | A second, equal request would find the first one's approval. AC-4 forbids that |

**Choice: A.**

- The model's turn is recorded with its requests before any of them is admitted. A step that resumes reads that turn and does not ask the model again, so the key stays the same.
- A new request from the model is in a new turn, or has another id. It has another key, and waits for its own approval, even for the same tool and the same arguments.
- The command's idempotency key contains the call key. Admitting it again returns the first result and never asks for a second approval.
- If a provider gives two requests of one turn the same id, the runtime numbers the later one before it records the turn. Today the second request silently receives the first one's answer.
- **Requests of one turn are independent.** While one waits for a person, the runtime still admits and sends the other tool calls of that turn. A person then sees every waiting call at once. The model gets its next turn when all of them have an answer. A question or a command that waits still pauses the turn, as today.
- A step that waits reports that it is waiting, as it does for a question. It is not reported as failed.

### 5. Calls from before the change

| Case | What happens |
|---|---|
| Journaled, no answer (`sending` is empty) | Today's behaviour: a read is sent again, a write is held for review |
| Answered | The answer is used |
| Parked for approval, not decided | The stored command has no arguments. It stays valid and can be decided. If approved, it takes the first row: a write is held |

The new field is left out of the stored command when it is empty. Otherwise the hash of an old command would change and its approval would never match. The alternative, to fill in the arguments of an old call from the model's turn, was rejected: a person would have approved something they were not shown.

### 6. Who sees the arguments, and for how long

| Where | Arguments |
|---|---|
| Approvals list, SDK, `aos approvals` | In full, only for a caller who holds the role. Anyone else gets the same answer as for a request that does not exist (ADR-0056, point 14) |
| Event stream | Never, and no hash of the command for a tool call: a short argument, such as an amount, can be guessed from its hash |
| Explain API | Tool, effect, status and the approval's outcome. It says that arguments are withheld |
| Logs and error messages | The tool's name only |

- The event stream already carries tool answers in full, and anyone who may read the execution can read them. The arguments get the stricter rule, because AC-2 says that a person without the role learns nothing.
- **Nothing is masked for the approver.** A masked value is a value the person did not approve.
- Characters that are invisible or change the reading direction are shown as codes, so that a text cannot look like another. Ordinary letters of every language stay readable. `aos approvals` prints them as codes today.
- **Kept** as long as the execution's other private state, like the model's requests, where the same text already is. There is no separate deletion today. Retention periods are Runtime Q12 and stay open.

### 7. What the model is told

A call that is not made is an answer to the model, not a failure of the step. The model can then choose another way, within the five tool rounds.

| Reason | The answer |
|---|---|
| Refused by a person | The call was not approved and nothing was sent, with the person's reason if there is one |
| Deadline passed | The call was not approved in time and nothing was sent |
| Denied by a rule, or nothing allows it | The rule, and that nothing was sent |
| Approved, then refused by the second check | It was approved, then refused when it was checked again, and nothing was sent |

- The answer has status 403, and is marked as coming from the runtime. A tool can answer 403 too, so the text says that nothing was sent.
- The person's reason is given as data, inside the marks used for a person's answer (ADR-0056, point 11).
- The runtime records these with `RecordToolAnswer`. For an outside tool the kernel accepts only an error status there, and only when no call is journaled and no approval is waiting or approved. No one can invent a successful answer for a call that was never made. The exception is an approval that the second check refused.
- Any other refusal, such as a changed revision or a stopped execution, is the runtime's own trouble and is not shown to the model.

**Waking up.** A decision wakes the step today only while the host that ran it is still up, and a passed deadline does not wake it at all. Approvals get the durable wake-up that questions already have.

### 8. Rules that stop a deployment

| Option | For and against |
|---|---|
| A. Keep the warning | A rule that looks like protection does not protect |
| **B. Refuse a `deny` or `require approval` about tools that cannot be enforced** | An application that ran with a warning may now be refused |
| C. Install it as a rule for all tools | Safe, but stops tools the author never named |

**Choice: B.** `aos run` and the server use the same check. The message names the rule and its agent or application.

| Rule | Result |
|---|---|
| `deny` or `require approval` with `tools with effects …`, or with words that cannot be read | **Refused** |
| The same verdicts about tools inside an agent's `profile`, which a run does not apply, unless the agent's own rules are at least as strict for those tools | **Refused** |
| The same verdicts about tools, dropped because the agent keeps one rule for each action, unless the rule that stays covers it | **Refused** |
| `require approval call X` for a role that is bound to no one | **Refused**, as ADR-0056 already does for other actions |
| `deny` or `require approval call X where …` | Installed for every call of X, with today's warning. It is stricter than written, so it protects |
| An `allow` that cannot be installed | Warning. It only gives less |
| `deny` or `require approval call X`, where the module declares no capability X | Installed, with a new warning. It may be a spelling mistake, but it may also come from a shared trait, so it is not refused |

Rules about other actions, such as `read` and `write`, keep their warnings.

**What changes for applications.** None of the samples has a rule that would now be refused. An application that has one stops deploying until its author changes the rule. An application with `deny call X` or `require approval call X` starts to obey it. The release notes must say both.

## Threats

| Threat | Answer |
|---|---|
| The arguments change after the approval | One stored text is approved, hashed and sent (points 2 and 3). A changed command has another hash, and the approval does not match |
| An approval is used twice | It admits one stored command with one key. A second admission returns the first result, and the sending mark is accepted once (points 3 and 4) |
| An approval for one call is used by another | It is found by work item, turn and request id, never by likeness (point 4) |
| Secrets or personal data in arguments | Shown only to holders of the role, and kept out of events, explanations and logs (point 6). The operator's keys never reach the model, so they cannot be in its arguments |
| A text that misleads the approver | Repeated members are refused, and hidden characters are shown as codes (points 2 and 6) |
| Two hosts resume the same step | Only one gets the sending mark (point 3) |
| An agent records its own answer, or approves itself | Answers and marks are the runtime's (points 3 and 7). An agent can never decide (ADR-0056, point 3) |
| A model asks again and again until someone gives in | Each call is a new request with its own arguments, and a step has five tool rounds. **Not solved:** the number of requests in one turn has no limit |
| The operator changes a tool's address between approval and sending | **Accepted.** The operator is trusted with addresses and keys, and could change them at any time |
| The tool itself does more than its name says | **Out of reach.** The approval covers what is sent, not what the tool does with it |

## Not included

- Approving a tool for the rest of a run.
- Conditions on argument values, such as `amount > 100`.
- Rules by effect class.
- A web page for approvers.

## Consequences

- A migration adds `arguments_json` and `sending` to `kernel.capability_call`. Both may be empty.
- Every tool call costs one more commit.
- During an upgrade, an older host must not run beside a newer one. It would hold a new write for review, which is safe, but it would not send it.
- An agent that records its own tool answers with `CompleteCapabilityInvocation` is refused. In this repository only the runtime does so.
- ADR-0039 and ADR-0056 have a note that points here. The language reference changes with the build.

## Which item builds what

| Item | Points |
|---|---|
| AOS-W-TOOL-RULES-ENFORCED | 1 and 8; answers recorded by the runtime (3); a call denied by a rule is an answer to the model (7) |
| AOS-W-APPROVE-TOOL-CALL | 2 to 7, except what the first item builds |
| AOS-W-SERVER-TOOLS | None of these points. It needs both, so that a server never offers a tool whose rule is not enforced |

## Built so far

AOS-W-TOOL-RULES-ENFORCED built its points with these details:

- **The other calls of a turn.** They are sent while one waits (point 4). AC-1 needs it, so it came with the first item.
- **The mark of a refusal.** The journal row of a call that the runtime refused has the effect `not-sent`. No tool can declare that effect and no call is admitted with it, so a tool's own 403 can never pass for the runtime's.
- **Rules from a trait.** A compiled module did not show a trait's rule that the agent does not keep. It now lists those about tools, so that a deployment can refuse them. The list is left out when it is empty, so other modules compile to the same text. A package that was built before has no list, and such a rule is not found in it until it is built again.
- **At least as strict** means that adding the rule to the agent's own would change nothing: the same verdict, the same approver and the same deadline for every tool it is about.
- **Delegation.** "May not have more than its delegator" (ADR-0051, rule 3) is now compared tool by tool. An agent that may call every tool is wider than one that is denied X.
- **Commands** use the same code for "one, and all of them". Their rules did not change.

AOS-W-APPROVE-TOOL-CALL built its points with these details:

- **Hidden characters** are turned into codes when the arguments are read (point 2), not only when they are shown. In JSON a code means the same character, so the approver, the journal and the tool have one text. A number keeps the digits the model wrote.
- **The kernel checks the arguments too.** It refuses a call whose arguments are not one readable object, whoever issues it.
- **A call without arguments is a call from before.** It gets no `sending` mark, so a host that resumes it treats it by the first row of point 5.
- **An answer needs the mark.** `CompleteCapabilityInvocation` is refused for a call that was never marked as being sent.
- **Two approvals for one call.** An agent's rule and the application's policy can each ask. The newest request decides what the step waits for and what the model is told.
- **Requests with one id** get `-2`, `-3` and so on after it (point 4), before the turn is recorded.
- **An explanation** also lists the request that waits, and links a tool call to its approval.
- **The in-memory store** now wakes a waiting step and finishes an interrupted decision, as PostgreSQL did.
- **A host without the tool.** A decision wakes the step on whichever host is up, and today a server offers no tools. Such a host does not mark an approved call, so the approval is kept for a host that can send it.
- **Waiting is not failing.** `aos run` says that it waits for a person and how to go on, and the server logs it as information.
- **Old approvals.** `aos approvals` says that the arguments of a call asked for before the change are not known, and that an approved write is then held.

## How each criterion is met

| Criterion of AOS-REQ-APPROVE-ONE-TOOL-CALL | Points | Check, on both stores |
|---|---|---|
| AC-1 Only X waits, and other tools go on | 1, 4 | One turn asks for X and Y. Y is sent, and X is not |
| AC-2 The approver sees the tool and all arguments, and others learn nothing | 2, 6 | Read the approval with and without the role. Search events, explanations and logs for a marker placed in the arguments |
| AC-3 Sent once, with the arguments shown, and the answer reaches the model | 2, 3 | A test tool counts calls and compares the arguments with the approval |
| AC-4 A new request needs its own approval | 4 | Ask twice with equal arguments, and get two approvals |
| AC-5 Refused or expired: nothing is sent, and the model is told | 7 | Refuse with a reason, and let a deadline pass. Read the model's next turn |
| AC-6 Stopped before sending: sent once. Stopped while sending a write: held | 3 | Stop the host at each mark and resume, also with two hosts at once |
| AC-7 `deny call X` is refused at admission | 1, 7 | With `allow tools` beside it. Nothing is sent |
| AC-8 A rule that cannot be enforced stops the deployment and the run | 8 | One test for each refused row, through `aos run` and the server |

## Questions decided

The owner accepted the proposed answer to each on 2026-12-30.

1. **Should a tool rule that cannot be enforced stop a deployment that only got a warning before?** Yes.
2. **May other tool calls of the same turn be sent while one waits?** Yes. The model asked for them together and without knowing any result. Holding every write of that turn would be stricter, but then one waiting call blocks tools that need no approval, against AC-1.
3. **When both `tools` and `call X` ask for approval from different roles, is the role on `call X` enough?** Yes, as for commands. Asking both roles, one after the other, would be stricter.
