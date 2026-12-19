# 0036 — Durable step execution is built on the Agent OS kernel, not on an external workflow engine

| Field | Value |
|---|---|
| Status | Accepted; toy-scale spike run and passing (see below) — the real fault-injection suite against the actual kernel is still pending |
| Date | 2026-11-28; option B facts corrected 2026-12-19, decision unchanged |
| Affects | Runtime §15.2, §8.3, §10, §11; resolves Runtime Q1; implements ADR-0014 within ADR-0003, ADR-0017 |

## Context

ADR-0014 fixes the semantics of durable execution: steps, a journal per assignment, reuse of recorded results, reconciliation of unknown outcomes and durable timers. It leaves open whether these are built on the Agent OS kernel or provided by an existing durable-execution engine.

### Requirements

| # | Requirement | Source |
|---|---|---|
| D1 | Execution state and events commit in one PostgreSQL transaction; one fenced owner per execution; **one source of truth** for execution progress | ADR-0003 |
| D2 | Every state change goes through kernel admission | ADR-0004 |
| D3 | Agent code need not be deterministic; recovery reuses recorded results | ADR-0014 |
| D4 | Journal per assignment, shared by successive instances; large payloads by reference | ADR-0014 |
| D5 | Unknown-outcome reconciliation, never blind retries | ADR-0014 |
| D6 | Durable timers delivered as kernel commands | ADR-0014 |
| D7 | MVP runs on PostgreSQL and object storage only; self-hosted and on-premises installable | ADR-0017 |
| D8 | First-class .NET; language-neutral supervisor protocol | Charter §12.2, Runtime §15.4 |
| D9 | No vendor-cloud dependency in the core | Charter P10 |

## Options

| Option | Fit | Main problems |
|---|---|---|
| **A. Temporal** (official .NET SDK) | Mature, proven durable execution; LLM calls as activities is an established pattern | Separate server cluster to run (D7); its workflow history becomes a **second source of truth** beside the kernel, creating dual-write between Temporal and kernel state (D1, D2); workflow code must be deterministic, so the agent loop must be split into workflow and activities around our own admission (D3) |
| **B. Durable Task Framework / Microsoft Agent Framework durable agents** | .NET-native; durable agents available | Managed backend (Durable Task Scheduler) is Azure-hosted (D9); the durable agents extension is stable since 1.16.0 (corrected, see below) and can run on your own compute, but the scheduler's local emulator keeps state in memory and is not for production; self-hosted PostgreSQL backends are community packages; deterministic orchestrator replay; same second-source-of-truth problem (D1) |
| **C. DBOS-style library** (.NET port) | Closest model: steps checkpointed in the application's own PostgreSQL, a library rather than a server | The .NET port is an unofficial alpha (official SDKs are Python, TypeScript, Go, Java); still its own tables and workflow model next to the kernel's |
| **D. pg_durable** (PostgreSQL extension) | Durable workflows inside PostgreSQL | Workflows written in SQL; requires a server extension loaded at startup, which many managed PostgreSQL services do not allow (D7); early versions |
| **E. Others** (Dapr Workflow, Restate, AWS Lambda durable execution) | Each viable in its ecosystem | Sidecar or server runtime, alpha .NET support, or a single-cloud dependency (D7, D9) |
| **F. Build on the kernel** | Satisfies D1–D9 by construction: the kernel already has leases with fencing, transactional outbox, idempotency records and PostgreSQL storage | We build and test the journal, recovery and timer subsystems ourselves |

The deciding requirement is **D1**. Every external engine keeps its own durable history of what has happened. Agent OS already has one: the execution's state and event log. Running two means two records of progress that must be kept consistent across failures, which is the problem ADR-0003 exists to avoid.

### Correction, 2026-12-19

This ADR first said that the durable agents extension for Microsoft Agent Framework was in preview. That was already out of date when it was written: `Microsoft.Agents.AI.DurableTask` 1.16.0 was published as a stable release on 2026-11-09, and 1.16.1 on 2026-12-05. The extension also supports self-hosted workers, not only Azure Functions.

**The decision does not change.** Preview status was never the deciding point. Option B still keeps its own durable history beside the kernel's (D1), and its managed scheduler is still an Azure service (D7, D9). Maturity is no longer an argument against it.

## Decision

**Option F.**

1. The step journal, recovery of instances from the journal, and durable timers are built on the Agent OS kernel and its PostgreSQL store, behind the Step Journal and Timer Service ports (ADR-0017).
2. The design follows the **library-in-your-own-database** pattern that DBOS demonstrates: step outcomes are checkpointed in the same PostgreSQL database as execution state, with no separate workflow server.
3. Proven semantics are borrowed, not reinvented: activity-style retry, heartbeat and timeout behaviour from Temporal and Durable Task; timer semantics from Durable Task; checkpoint-per-step from DBOS.
4. No external workflow engine is a dependency of the MVP or of the kernel's contracts.
5. External engines remain usable **around** Agent OS: a customer's Temporal or Durable Task workflow may start and await Agent OS executions through the public API.
6. FlowOS components may implement the journal or timer ports if they meet ADR-0014's semantics, through the reuse process in ADR-0017.

## Validation spike (before Phase 4)

| Check | Exit criterion | Status |
|---|---|---|
| Fault-injection harness | Kill the supervisor, agent host, kernel node and database connection at **every** journal and commit boundary in a scripted multi-agent run; after recovery, no recorded model or tool call is repeated, no command is applied twice, and final state equals a run with no faults | **Run at toy scale.** A single-process worker journaling a 3-step assignment to real PostgreSQL, real-process-killed (`Environment.FailFast`) at every journal boundary and resumed: 10/10 scenarios pass. This caught a real bug (see findings) and is evidence the technique and the PostgreSQL-backed journal shape work — it is **not** the full-scale multi-node check this row asks for, which needs the real kernel (leases, outbox, step journal) from W2/W3 |
| Unknown-outcome handling | Writes without idempotency keys are reconciled or suspended, never re-sent, in 100% of injected cases | **Demonstrated the failure mode, then the fix.** The toy worker's first version blindly retried the external effect after a crash between the call and its outcome being journaled, duplicating it — exactly the failure this row exists to prevent. Fixed by giving the call an idempotency key the receiver dedupes on (a unique constraint in the toy schema), matching this ADR's own decision. Not yet run against a case with no idempotency key available at all (the suspend-and-ask path) |
| Timers | Timers survive kernel failover and fire at least once; the receiving transition is idempotent | Restart and at-least-once firing tested on PostgreSQL ([ADR-0050](0050-durable-timers.md)); kernel failover not yet run |
| Throughput | Journal writes sustain the target step rate of the reference MVP workload on one PostgreSQL instance with p99 journal write latency under 20 ms | Not yet run |
| Effort | Journal, recovery and timer subsystems reach the exit criteria within the effort budget set in the Phase 4 plan | Not assessable until W2/W3 are under way |

Full results: [spikes/durable-execution-spike/SPIKE-FINDINGS.md](../../../spikes/durable-execution-spike/SPIKE-FINDINGS.md) (analysis, including the bug it caught and fixed) and [spikes/durable-execution-spike/REPORT.md](../../../spikes/durable-execution-spike/REPORT.md) (regenerable raw output).

**Revisit trigger:** if the real-scale spike (once W2/W3 exist) fails the fault-injection criteria after remediation, or exceeds its effort budget by more than 50%, re-evaluate Option A or C **as an implementation of the journal and timer ports only**, never as the orchestrator or the source of truth for execution state.

## Alternatives considered

Options A–E above.

## Consequences

- One source of truth for execution progress; recovery logic and governance live in the same system.
- The MVP needs only PostgreSQL and object storage, which keeps self-hosting simple.
- Agent OS owns a correctness-critical subsystem. The fault-injection harness becomes a permanent part of CI.
- Agent OS does not inherit an external engine's tooling (history browsers, replay debuggers). Equivalent views are provided through the Explain API and Studio replay (Runtime §14).

## Sources

- [Temporal .NET SDK announcement](https://temporal.io/blog/introducing-temporal-dotnet), [Temporal Durable AI](https://docs.temporal.io/ai), [TemporalCommunity.Extensions.AI (NuGet)](https://www.nuget.org/packages/TemporalCommunity.Extensions.AI)
- [Durable agents with Microsoft Agent Framework](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework), [Microsoft.Agents.AI.DurableTask (NuGet)](https://www.nuget.org/packages/microsoft.agents.ai.durabletask/), [LLL.DurableTask.EFCore.PostgreSQL (NuGet)](https://www.nuget.org/packages/LLL.DurableTask.EFCore.PostgreSQL/), [Durable Task Scheduler and its emulator](https://learn.microsoft.com/en-us/azure/durable-task/scheduler/durable-task-scheduler)
- [Dbos.Transact .NET port (NuGet)](https://www.nuget.org/packages/Dbos.Transact/), [Running durable workflows in Postgres using DBOS](https://supabase.com/blog/durable-workflows-in-postgres-dbos)
- [Introducing Durable Functions in PostgreSQL (pg_durable)](https://techcommunity.microsoft.com/blog/adforpostgresql/introducing-durable-functions-in-postgresql/4526821), [pg_durable on PGXN](https://www.pgxn.org/dist/pg_durable/)
- [Restate.Sdk (NuGet)](https://www.nuget.org/packages/Restate.Sdk), [AWS Lambda durable execution SDK for .NET](https://aws.amazon.com/about-aws/whats-new/2026/07/lambdadf-dotnet/)
