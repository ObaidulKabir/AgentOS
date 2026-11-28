# 0014 — Agents run as durable, journaled steps; unknown external outcomes are reconciled; timers are durable

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Runtime RT-05 (§8.3, §10.3), RT-11 (§11), RT-13 (§10.4) |

## Context

The charter requires long-running, recoverable execution (P9). Agent work consists of expensive, non-deterministic model calls and tool calls with real-world side effects. Workflow engines that recover by deterministically replaying code do not fit: model output differs on every call, and re-issuing a payment or an email is not acceptable.

## Decision

1. An agent instance runs as a sequence of bounded **steps**: resolve context, reason, act, record.
2. The AEE supervisor writes a durable **step journal per assignment** (shared by successive instances working on it): context snapshot IDs, model requests and response references, tool calls with intent recorded **before** sending and outcome after, commands with kernel results.
3. Recovery **reuses journaled results** and never repeats a call whose result was recorded. Reproducibility comes from recording, not from deterministic recomputation; agent code does not have to be deterministic.
4. A call with no recorded outcome is handled by its effect class: reads are re-issued; writes with idempotency keys are re-issued with the same key; commands are re-issued with the same idempotency key.
5. A write to an external system whose outcome is unknown is **never blindly retried**. The runtime calls the capability's declared status query if there is one; otherwise it marks the call `uncertain`, suspends the step and routes the decision to approval or to the application's declared remediation.
6. Deadlines, retry back-off, approval timeouts, periodic checks and leases are **durable timers** stored with execution state and delivered as commands. No correctness-relevant timer lives only in memory.

Whether the journal and timers are built on the Agent OS kernel or on an adopted durable-execution engine remains open (Runtime Q1). Any choice must satisfy this decision.

## Alternatives considered

- **Deterministic replay of agent code.** Requires deterministic agents, which model calls are not.
- **Restart the whole assignment on failure.** Simple, but repeats paid calls and side effects.
- **Retry all calls with exponential back-off.** Duplicates irreversible effects.

## Consequences

- Journals add write load and storage; large payloads are stored by reference.
- Capabilities with irreversible effects should declare status queries; policy may require them.
- Some failures will wait on a human. That is intended for effects that cannot be checked automatically.
