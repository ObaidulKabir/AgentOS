# Agent OS — Architecture Overview

Agent OS is an operating-system layer for multi-agent applications: applications declare *what* work must be achieved and under *which* rules, while the kernel enforces admission, budgets, quality gates, and durable recovery.

## High-level architecture

```mermaid
flowchart LR
    AOL["AOL Source (.aol)"] --> Compiler["Compiler & Checker"]
    Compiler --> Pkg[".aopkg (CSM + Lock)"]
    Pkg --> API["AgentOS.Api (REST + SSE + Explain)"]
    Client[".NET SDK / HTTP Caller (OIDC Bearer Token)"] --> API
    API --> Kernel["Kernel Admission Pipeline"]
    Kernel --> Store[("PostgreSQL 18 Execution Log & Access Registry")]
    Kernel --> Worker["Execution Worker & Coordination Spaces"]
    Worker --> InfGW["Inference Gateway (OpenAI-compatible, Anthropic Messages)"]
    Worker --> ToolGW["Tool Gateway (MCP, HTTP)"]
    Worker --> Quality["Independent Quality Engine (L1 Deterministic + L2 Model)"]
    Quality --> Kernel
```

## Core building blocks

1. **Agent Objective Language (AOL) & Compiler (`AgentOS.Language`, `AgentOS.Compiler`):**
   - Statically checks types, refinements, capability conformance, work-item dependency graphs (acyclic), autonomy-rule composition (most-restrictive-wins), contracts, and reactions.
   - Lowers to a canonical JSON representation (CSM) and packages `.aopkg` archives with content-hash locks.
2. **Execution Kernel & Admission Pipeline (`AgentOS.Kernel`):**
   - Single gatekeeper for every state change: Envelope → Deduplication (idempotency keys) → Authentication → Permission → State Validity → Autonomy → Policy → Budget (money & token reserve/settle) → Apply.
   - Lease fencing (`kernel.lease`) serializes commits so stale nodes fail closed.
3. **Durable Execution Store (`AgentOS.Persistence`):**
   - PostgreSQL 18 stores execution state, ordered event streams, step journals, model-call journals, capability calls, artifact versions, quality verdicts, durable timers, and the access registry.
   - Forward-only SQL migrations (`db/migrations/`) run via a one-shot `migrate` command before starting a new server release.
4. **Runtime Services & Gateways (`AgentOS.Runtime.Services`, `AgentOS.Agent`, `AgentOS.Gateways`, `AgentOS.Resources`):**
   - Schedules dependency-ordered work items, runs directed collaboration spaces, executes reactions on budget/execution events, and routes model calls across provider adapters with fallback chains and ModelLattice-compatible offering selection.
   - Mediates MCP and HTTP tool calls through admission and journaling.
5. **Independent Quality Engine (`AgentOS.Quality`):**
   - Runs contract criteria cheapest-first (deterministic L1 evaluators before L2 model judges from an independent model family), journals verdicts as evidence, and drives bounded remediation (`revise`, `escalate model`, `fail`).
6. **Consumption & Observability (`AgentOS.Api`, `AgentOS.Client`, `AgentOS.Cli`):**
   - REST execution start/read API, Server-Sent Events (`/v1/executions/{id}/events/stream`) with `Last-Event-ID` resume, Explain API (`/v1/executions/{id}/explanation`), `.NET` client SDK, and the `aos` developer CLI (`check`, `fmt`, `test`, `build`, `run --local`).

## Further reading

- [Architecture & Vision Charter](../architecture/00-charter.md)
- [Runtime Architecture](../architecture/03-runtime.md)
- [System requirements](../operations/system-requirements.md) and [Single-machine runbook](../operations/single-machine.md)
