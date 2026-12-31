# 0039 — Tool calls go through an admitted InvokeCapability command and the Tool Gateway

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Kernel, journal and HTTP gateway built and tested; runtime wiring that calls a tool from a work item is not yet |
| Date | 2026-12-17 |
| Amended by | [ADR-0064](0064-rules-and-approval-for-one-tool-call.md) (accepted 2026-12-30, built for local runs): an admitted call carries its arguments and is marked before it is sent, the runtime records its answer, and the key a tool receives covers the execution |
| Affects | Runtime RT-06, RT-07, §9.3 (Tool Gateway), §10.3; AOL autonomy verb `call <Capability>` (AOL §4.3, RT-14); MVP milestone M2 |
| Builds on | [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (journal before send, reconciliation), [ADR-0015](0015-capability-mediated-aee-and-gateways.md) (gateways), [ADR-0037](0037-autonomy-action-vocabulary-mapping.md) (action keys) |

## Context

Agents may only reach the outside world through capabilities (ADR-0015). Model calls already leave through the Inference Gateway, and their journaling and budgets are built. Tool calls do not exist yet: the Tool Gateway is marked PROPOSED in the runtime (§9.3), and nothing invokes a tool.

The AOL language already accepts `uses Search` and `call <Capability>` in autonomy and policy blocks. Market Brief declares a web search tool. Those rules compile but are reported as "not enforced yet", because the kernel has no command that invokes a capability outside a model's own tool-use loop (ADR-0037).

A tool call can send a request, book something or spend money, so it needs the same durability as a model call. Without a journaled intent, a retried step could repeat an irreversible effect.

## Decision

1. **Every tool call is an admitted command.** A tool call is an `InvokeCapability` command with the target capability, the arguments and an idempotency key. The kernel admits it through the usual stages: permission, autonomy (action `capability.invoke`, with the capability's effect class), policy, and budget for priced tools. Only then does the Tool Gateway send the call. This implements `call <Capability>` from ADR-0037.

2. **Journal the intent before sending, the outcome after.** Following ADR-0014 rule 2, the supervisor records the intent (capability, arguments reference, idempotency key) before the gateway sends anything. The outcome (response reference, status, error) is recorded when it arrives. On recovery, a recorded outcome is reused and never requested again.

3. **Recovery follows the effect class.** The rules of ADR-0014 rule 4 apply:
   - `none`, `read.internal` and `read.external` calls are re-issued if no outcome was recorded.
   - `write.*` calls are re-issued only with the same idempotency key, and only when the tool accepts keys.
   - A write with no recorded outcome whose capability has no status query is marked `uncertain`, and the step is suspended for approval or the application's remediation. It is never blindly retried.

4. **Capabilities are declared in AOL; bindings are configured per environment.** An AOL `capability` declares its inputs, outputs and effect class. A tool binding names how to reach it (kind `http` or `mcp`, the address, and an allowed host list) and is kept in the environment configuration, not in the AOL file. Credentials are referenced by environment variable name, as provider keys already are (`apiKeyEnv`). A key never appears in a file the application ships.

5. **Egress is restricted.** The gateway sends requests only to hosts named in the binding. Any other target is refused at the gateway, and the refusal is recorded.

6. **Delivery order.**
   - **Step one: HTTP tools.** A JSON request and response over HTTPS, with a method, a path template and the declared arguments. Idempotency keys go in a header when the binding names one.
   - **Step two: MCP tools.** An MCP client adapter. The client library choice is made in a short spike, because it affects the adapter and its tests.
   - Market Brief's `Search` runs against a recorded response in tests. A real search provider is a choice the user must make, because it means an account and a key.

7. **Model-chosen tool calls use the same path.** Point 7 of the original decision is amended (see the amendment below): a tool the model asks for is an `InvokeCapability` like any other.

## Alternatives considered

- **Agents call tools directly with scoped credentials.** Fewer hops, but metering, policy and secret handling spread across every agent. ADR-0015 already rejected this.
- **Tools only inside a model's tool-use loop.** Simpler, but then a deterministic step that calls an API, and every irreversible effect outside a model call, would have no admission, journal or budget.
- **Build MCP first.** MCP needs a client library choice that the HTTP path doesn't, and HTTP covers Market Brief's needs. Doing HTTP first lets the admission and journal work land without waiting on that choice.

## Consequences

- A new command (`InvokeCapability`), new events (`Capability.InvocationRecorded`, `Capability.InvocationCompleted`), and a journal table for capability calls. Each needs a migration.
- The autonomy rules for `call <Capability>` become enforced. Applications that use them start getting real refusals, and their existing `uses` declarations need the effect class filled in.
- Tool bindings add environment configuration that must be checked at deploy time, the same as providers.
- Recovery gains a `write` path that can stop and wait for a human, which is intended by ADR-0014.

## Decisions taken on acceptance

1. **Secrets store:** environment variables first, as decided for providers. The secrets store follows separately.
2. **Idempotency key:** a hash of execution ID, step ID and the call's sequence number within the step. Not yet generated, because the admitted command isn't built.
3. **Egress:** the tool's address is the only host it may call. Allowed-host lists wait for a binding that needs more than one.
4. **MCP library:** chosen in a spike after the HTTP path.
5. **Reads in the journal:** recorded and reused on recovery.

## Amendment (accepted 2026-12-17, with the defaults below): the model chooses the tool

The model, not the work item, decides when to call a tool. This replaces the call-site syntax that was under consideration, and it reverses point 7 above.

1. **Each tool request is admitted before it is sent.** When a model reply asks for a tool, the runtime records `InvokeCapability` with the request's identity as the idempotency key, and only then sends it through the Tool Gateway. The answer is recorded with `CompleteCapabilityInvocation` and only then returned to the model. Nothing the model asks for skips admission, the journal or the autonomy rules.
2. **The model sees only the tools its agent may use.** The set is the capabilities the agent declares with `uses` and that have an environment binding, further narrowed by its autonomy rules. A tool outside that set is never offered, so the model cannot ask for it.
3. **A tool answer is untrusted data.** It goes back to the model marked as an external result, not as instructions (ADR-0013).
4. **The loop is bounded.** A step allows at most a fixed number of tool rounds (proposed: 5). Reaching the limit ends the step as failed, with the reason recorded.
5. **Each model turn is still a model call.** Every turn that follows a tool answer is a `BeginModelCall` with its own budget reservation, so the cost of the loop is counted the same way as any model call.
6. **Recovery follows the effect class (rule 3 of the original decision).** A recorded answer is reused and the model is given it again without repeating the call. An unanswered read is sent again. An unanswered write is never sent again: the step is suspended as uncertain.
7. **Recordings include tool turns.** Recorded providers replay both a request for a tool and the final answer, so tests can cover the loop without a network.

### Decisions taken on acceptance

1. Five tool rounds per step.
2. A tool error goes back to the model, which chooses again. The runtime does not retry on its own.
3. No storage by reference for this step. Answers get a fixed size cap, and the rest is recorded.

### Built

- Kernel: the `InvokeCapability` and `CompleteCapabilityInvocation` commands with their checks, the journal in both stores (migration `0009`), and `capability.invoke` enforcement. A tool request for a capability with no binding is refused by admission.
- Gateways: the HTTP Tool Gateway behind `IToolGateway`, and the inference gateway's turn call (tool definitions, tool requests and answers in, text or tool requests out).
- One model call per turn, with a turn number and a repeat rule (migration `0010`).
- The tool loop in `src/AgentOS.Agent/StandardLoop.Turns.cs`. A step that lists tools runs it; a step without tools runs the plain call as before.
  - A turn that asks for tools journals its requests (migration `0011`). Its content reads "tool request: NAME", so "answered" keeps one meaning.
  - Each request is admitted, sent through the Tool Gateway, and answered before the next turn. Answers reach the model as external, untrusted data.
  - A request for a tool the step does not offer is answered 404 without being sent. Bad arguments are answered 400 without being sent.
  - A write whose answer was lost is held for review and not sent again. A read is sent again on a resumed run.
  - Five tool rounds per step; a sixth request fails the step.
- Tests: kernel, gateway, PostgreSQL and runtime suites. The runtime suite includes 5 loop scenarios run against a scripted model and a fake tool endpoint.

### Still to build

- Recorded providers that replay tool turns for local runs, and Market Brief's search run against them.
- Wiring from the application's declarations (`uses`, bindings) to `WorkStep.Tools` and `ToolCatalog`, so `aos run` offers tools without code.

## Open questions for review

1. **Secrets store.** Environment variables are the first step. Should the secrets store (Domain Model §11.3) come with this, or after?
2. **Idempotency key shape.** Proposed: a hash of execution ID, step ID and the call's sequence number within the step, so a re-issued call always carries the same key.
3. **Where egress lists live.** Proposed: in the tool binding in environment configuration, next to the address.
4. **MCP client library.** To be chosen in a spike. The choice does not change this decision.
5. **Read calls in the journal.** Proposed: record read outcomes too, and reuse them on recovery, as ADR-0014 rule 3 does for every journaled result. A replayed read may then return older data than a fresh one would. That is accepted, because the step's reasoning was made on the data it actually received.
