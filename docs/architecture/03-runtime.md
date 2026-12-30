# Agent OS — Runtime Architecture

| Field | Value |
|---|---|
| Version | 0.4 (Draft; core decisions locked) |
| Date | 28 November 2026 |
| Status | Draft for architecture review |
| Baseline | [Charter v1.0](00-charter.md), [Domain Model v0.1](01-domain-model.md), [AOL Language Architecture v0.2](02-aol-language.md) |
| Roadmap phases | Phase 4 — Core Runtime; Phase 5 — Event and State Infrastructure |
| Resolves (proposed) | Charter §17 "Runtime" and "Event Fabric"; Domain Model Q2, Q9; AOL Q4, Q7 |

---

## 0. How to Read This Document

### 0.1 Purpose

This document defines how Agent OS runs applications: the logical kernel, the admission pipeline, the Event Fabric, state and persistence, scheduling, the Agent Execution Environment (AEE), the inference and tool gateways, durable execution and recovery, and deployment topology.

It is an architecture document. It fixes responsibilities, guarantees and boundaries between runtime services. It does not choose specific products except where the charter already names candidates (Charter §16); infrastructure choices sit behind ports (§15) and are recorded as ADRs when made.

Context management internals (relevance, compression, memory stores) belong to the Context OS Architecture. Optimization algorithms and evaluator methodology belong to the Resource & Quality Architecture. This document defines only the runtime contracts those subsystems plug into.

### 0.2 Status markers

**[LOCKED]** restates a charter decision, **[LOCKED — ADR-NNNN]** is locked by that ADR (section detail beyond the ADR's decision text stays proposed), **[PROPOSED]** is introduced here, **[OPEN]** is deliberately undecided and listed in §17.

### 0.3 Constraints inherited [LOCKED]

| Source | Constraint |
|---|---|
| Charter §3 | Logical kernel with dedicated execution environments |
| Charter §3, §8 | Event-driven by default; authoritative state with durable event history |
| Charter §8.4 | Pure event sourcing everywhere is not mandatory; idempotency, duplicate handling, concurrency control and recovery are required |
| Charter §9 | AEE with Reasoning, Context, Memory, Tool, Collaboration, Artifact, Resource and Governance interfaces |
| Charter §9.1 | An agent does not need a permanently running process |
| Charter §11.3 | Provider connection resolution and inference execution are separate concerns |
| Charter §12.4 | Control plane and execution plane are independently deployable |
| Charter §13 | Multi-tenancy, sandboxing, network/tool restrictions, secrets management, audit trails, observability |
| Charter §16 | FlowOS may be reused for infrastructure but must not become a mandatory dependency |
| Domain Model DM-04 | The Execution is the consistency boundary for runtime state |
| Domain Model DM-05 | Agents change state only through admitted commands |
| AOL AOL-07 | Reactions issue commands that pass admission like any other |

### 0.4 Runtime decisions (summary)

| ID | Decision | Section | Status |
|---|---|---|---|
| RT-01 | Each execution has exactly one **owning kernel node** at a time (lease with fencing), which processes its commands serially | §3.2 | LOCKED — [ADR-0003](decisions/0003-execution-consistency-and-single-owner.md) |
| RT-02 | State changes and their events commit in **one transaction**; events are published from a transactional outbox | §3.4 | LOCKED — [ADR-0003](decisions/0003-execution-consistency-and-single-owner.md) |
| RT-03 | Total order **within** an execution; no global order across executions; at-least-once delivery with idempotent consumers | §5.3 | LOCKED — [ADR-0016](decisions/0016-event-delivery-guarantees.md) |
| RT-04 | One **admission pipeline** with a fixed stage order is the only way to change runtime state | §4 | LOCKED — [ADR-0004](decisions/0004-admission-of-all-state-changes.md) |
| RT-05 | Agents run as a sequence of durable **steps**; recovery reuses **journaled** results instead of re-running model or tool calls | §8.3, §10 | LOCKED — [ADR-0014](decisions/0014-durable-steps-journal-and-reconciliation.md) |
| RT-06 | The AEE is capability-mediated: agent code sees only the eight OS interfaces, holds no credentials and reaches nothing directly | §8.2 | LOCKED — [ADR-0015](decisions/0015-capability-mediated-aee-and-gateways.md) |
| RT-07 | All model and tool calls leave through an **Inference Gateway** and a **Tool Gateway**, which hold credentials, meter usage and enforce policy | §9 | LOCKED — [ADR-0015](decisions/0015-capability-mediated-aee-and-gateways.md) |
| RT-08 | The execution plane keeps running through temporary control-plane outages | §12.2 | Proposed (needs security review, Q11) |
| RT-09 | Infrastructure sits behind ports; the MVP runs entirely on PostgreSQL plus object storage | §15 | LOCKED — [ADR-0017](decisions/0017-ports-and-postgresql-first-mvp.md) |
| RT-10 | Isolation is tiered (in-process, sandboxed process/container, micro-VM) and the tier is chosen by policy from declared effects | §8.6 | Proposed (needs security review) |
| RT-11 | Timers, deadlines and retries are durable kernel objects, never in-memory | §11 | LOCKED — [ADR-0014](decisions/0014-durable-steps-journal-and-reconciliation.md) |
| RT-12 | Executions never change application version in place; upgrade means a new execution, optionally seeded from a checkpoint | §10.6 | LOCKED — [ADR-0002](decisions/0002-immutable-definitions-and-version-pinning.md) |
| RT-13 | External effects whose outcome is unknown after a failure are **reconciled**, never blindly retried | §10.4 | LOCKED — [ADR-0014](decisions/0014-durable-steps-journal-and-reconciliation.md) |
| RT-14 | Every AOL autonomy/policy verb maps to exactly one kernel admission action key; no two verbs share a key | §4.4 | Proposed — [ADR-0037](decisions/0037-autonomy-action-vocabulary-mapping.md) |

### 0.5 Revision history

| Version | Changes |
|---|---|
| 0.1 | Initial draft |
| 0.4 | Build-vs-adopt for durable execution resolved: build on the kernel (ADR-0036) |
| 0.3 | RT-01 to RT-07, RT-09, RT-11 to RT-13 locked (ADR-0002, 0003, 0004, 0014 to 0017); RT-08 and RT-10 stay proposed pending security review |
| 0.2 | Self-review fixes: permission checked before state validity (no existence leaks); step journal belongs to the assignment so replacement instances continue it; failed instances are terminated and replaced while suspended ones keep identity; evaluation costs charged to the gated work item; timer command named `FireTimer`; MVP coverage corrected to items 5–12 |

---

## 1. Goals and Non-Goals

### 1.1 Goals [PROPOSED]

1. **Correctness first.** Authoritative state is never lost, never contradicts its event history, and every change is attributable to an admitted command.
2. **Recoverable by default.** Any process can die at any moment without losing logical progress or repeating external side effects (P9).
3. **Governed at one choke point.** Permissions, autonomy, policy and budgets are enforced in one admission pipeline and in the gateways, never in agent code.
4. **Economical with expensive calls.** Model and tool calls are the main cost; the runtime never repeats one it has already paid for, unless policy asks it to.
5. **Small to start, able to grow.** The same architecture runs on a laptop, a single PostgreSQL-backed cluster, and a distributed multi-region deployment.
6. **Observable and explainable.** For any agent action, the runtime can show what it saw, which model and tools it used, what it cost and why it was allowed.

### 1.2 Non-goals [PROPOSED]

- Real-time or sub-second control loops. Agent steps take seconds to minutes; the runtime optimizes for durability and governance, not microsecond latency.
- Deterministic replay of model reasoning. Models are not deterministic; the runtime achieves reproducibility by recording, not by recomputing (§8.3).
- Being a general workflow engine. Executions are driven by objectives, work items and admission, not by user-written workflow code.

---

## 2. Runtime Topology

### 2.1 Planes and services [PROPOSED]

```mermaid
flowchart LR
    subgraph CP["Control plane"]
        REG[Application & Package Registry]
        DEP[Deployment Service]
        IAM[Identity, Tenancy & Policy Admin]
        ML[ModelLattice Adapter & Cache]
        GB[Global Budget & Quota Service]
        OBSQ[Observability Query & Audit Store]
    end

    subgraph EP["Execution plane"]
        API[Runtime API & Event API]
        K[Execution Kernel shards<br/>admission · state · outbox]
        EF[(Event Fabric)]
        PL[Planner]
        RM[Resource Manager]
        SCH[Scheduler]
        QE[Quality Engine]
        CB[Coordination Broker]
        CS[Context Service]
        AS[Artifact Service]
        RCV[Recovery Manager]
        subgraph HOSTS["Agent Hosts"]
            AEE1[AEE + Supervisor]
            AEE2[AEE + Supervisor]
        end
        IG[Inference Gateway]
        TG[Tool Gateway]
    end

    DEP -- pinned CSM + policies --> K
    API -- commands --> K
    K -- events --> EF
    EF --> PL & RM & SCH & QE & CB & RCV & API
    PL & RM & SCH & QE & CB & RCV -- commands --> K
    SCH -- place instance --> HOSTS
    AEE1 & AEE2 -- interfaces --> K & CS & AS & CB & RM
    AEE1 & AEE2 -- reason / invoke --> IG & TG
    RM -- resolve models --> ML
    IG -- usage --> RM
    K -- audit --> OBSQ
```

- **Control plane** holds things that change rarely and are shared across executions: packages, deployments, tenancy and identity, policy administration, ModelLattice projections, tenant-wide budgets and quotas, and long-term observability and audit storage.
- **Execution plane** holds everything needed to run executions: kernel shards, the Event Fabric, OS services, agent hosts and gateways.

Every OS service other than the kernel is a **command issuer and event consumer**. The planner, scheduler, quality engine and recovery manager have no write access to runtime state; they react to events and issue commands with origin `system` (Domain Model §2.7).

### 2.2 Mapping to the charter's runtime components (Charter §9.2) [PROPOSED]

| Charter component | Runtime service here | Responsibility |
|---|---|---|
| Application Host | Deployment Service + Runtime API | Loads pinned application versions into the execution plane, starts executions |
| Specification Compiler | AOL compiler (library), used by Registry and Deployment Service | Validates and re-validates CSM; never runs on the hot path |
| Planner | Planner | Decomposes objectives, proposes work items (§6.1) |
| Scheduler | Scheduler | Decides when and where work and instances run (§7) |
| Agent Host | Agent Hosts + AEE Supervisor | Runs agent instances in isolated environments (§8) |
| Coordination Broker | Coordination Broker | Collaboration spaces, interactions, delegation protocols |
| Context Service | Context Service | Resolves context views; stores memory (detailed in Context OS) |
| Artifact Service | Artifact Service | Content-addressed artifact storage and lineage |
| Resource Manager | Resource Manager + Inference/Tool Gateways | Allocations, budgets, profiles; metering through gateways (§9) |
| Quality Engine | Quality Engine | Runs gate evaluations and remediation (§6.3) |
| State and Event Engine | Execution Kernel + Event Fabric | Authoritative state, admission, ordered events (§3–§5) |
| Recovery Manager | Recovery Manager | Detects failures, restores executions and instances (§10) |

---

## 3. Execution Kernel

### 3.1 Responsibility [PROPOSED]

The kernel is the only component that writes runtime state. For each execution it:

1. receives commands,
2. runs admission (§4),
3. applies the resulting state transition,
4. appends the resulting events to the execution's stream,
5. commits all of it atomically,
6. replies to the issuer.

It is "logical" in the charter's sense: a horizontally sharded service, not one process. The unit of sharding is the execution.

### 3.2 Execution ownership (RT-01) [LOCKED — ADR-0003]

- Each active execution is owned by exactly one kernel node at a time, through a **lease** recorded in the state store.
- Every lease has an increasing **epoch**. Every transaction the owner commits includes the epoch, and the store rejects writes with a stale epoch (fencing). A node that lost its lease, for example after a network partition, therefore cannot corrupt state even if it still believes it is the owner.
- The owner processes that execution's commands **serially**. This is what gives the execution its total order and makes invariants (dependency readiness, gate status, budget totals) easy to enforce without distributed locking.
- Leases are rebalanced when nodes join or leave. Moving an execution is cheap: the new owner loads the latest state snapshot and continues.

Serial processing per execution is not a throughput limit in practice: a command is processed in milliseconds, while agent steps that produce commands take seconds. Executions with very large agent populations may need sub-partitioning (for example per objective), which is [OPEN] (§17, Q3).

### 3.3 Command processing [PROPOSED]

```mermaid
sequenceDiagram
    participant I as Issuer (agent, service, human, reaction)
    participant K as Kernel (owner of exe_X)
    participant DB as State store
    participant O as Outbox relay
    participant EF as Event Fabric

    I->>K: Command (idempotencyKey, expected revision)
    K->>DB: dedupe lookup (idempotencyKey)
    alt already processed
        K-->>I: previous result
    else new
        K->>K: admission pipeline (§4)
        K->>DB: BEGIN; update state; insert events; insert outbox rows; record key; COMMIT (epoch-fenced)
        K-->>I: Accepted (events, new revision) or Rejected (reason)
        O->>DB: read outbox
        O->>EF: publish events
        O->>DB: mark published
    end
```

### 3.4 State and events commit together (RT-02) [LOCKED — ADR-0003]

- The state update, the new events and the record of the idempotency key are written in **one transaction**. State and events therefore cannot diverge, which is the domain contract in Domain Model §12.5.
- Events reach the Event Fabric through a **transactional outbox**: a relay publishes committed outbox rows and marks them published. Publication is at-least-once; the event ID lets consumers drop duplicates.
- The execution's event stream in the state store is the **record of truth**. The Event Fabric is the **distribution mechanism**. If the two ever disagree, the store wins and the fabric is repaired by republishing.

### 3.5 Runtime state model [PROPOSED]

The charter does not require pure event sourcing (Charter §8.4). The proposed model for runtime state is **state-stored with a complete event log**:

- Current state of each runtime object is stored directly and updated in place inside the transaction.
- Every change also appends an event, so the log is complete and replayable.
- Snapshots are therefore cheap: the current state *is* the snapshot. Checkpoints (§10.2) record the sequence number at which state was captured together with agent working-memory references.

Individual subsystems MAY choose full event sourcing internally (for example the Coordination Broker's interaction log, which is naturally append-only) as long as the kernel contract holds.

---

## 4. Admission Pipeline (RT-04)

### 4.1 Stages [LOCKED — ADR-0004]

Every command, from every origin, passes the same stages in the same order. The first stage that rejects ends processing.

| # | Stage | Checks | Failure result |
|---|---|---|---|
| 1 | Envelope | Schema, size, known command type, tenant matches execution | `CommandRejected(invalid)` |
| 2 | Deduplication | Idempotency key already processed? | Return the earlier result |
| 3 | Authentication | Issuer principal valid; agent-instance session bound to its agent and execution; delegation chain verifiable | `CommandRejected(unauthenticated)` |
| 4 | Permission | Effective grants of the principal (and every link of the delegation chain) allow the action on the target | `CommandRejected(forbidden)` |
| 5 | State validity | Target exists, is in a state that allows the command, expected revision matches | `CommandRejected(conflict)` |
| 6 | Autonomy | Agent-origin commands are allowed by the agent's effective autonomy boundary (definition ∩ profile ∩ grants) | `CommandRejected(autonomy)` or route to approval |
| 7 | Policy | Compiled policy bundle for tenant, environment, application, execution and space; most-restrictive-wins (Domain Model §11.5) | `CommandRejected(policy)` or route to approval |
| 8 | Budget | Required reservations are possible on every budget in the scope chain | `CommandRejected(budget)` or route to approval per policy |
| 9 | Approval routing | Any stage returned `require-approval` → the command is **parked** and `Approval.Requested` is emitted | Command waits; resumes from stage 4 when approved |
| 10 | Apply | Domain transition logic produces new state and events | Commit (§3.4) |

### 4.2 Properties [PROPOSED]

- **Fast and local.** Stages 1–9 use only data the owning kernel node holds in memory or can read in one round trip: execution state, compiled policy bundles, grant sets and budget totals. Guards and policy conditions are bounded-cost expressions (AOL §6.1), so admission never calls a model or an external service.
- **Explainable.** Every decision records which stage decided and which rule matched. A rejected agent command produces a `CommandRejected` event the agent can read through its Governance Interface, so it can adapt rather than retry blindly.
- **Permission before state.** Permission is checked before state validity so that a principal without access cannot learn whether a target exists or what state it is in from the rejection reason.
- **Re-checked after waiting.** A parked command is re-admitted from stage 4 after approval, because grants, state or budgets may have changed while it waited.
- **Dry-run.** The Governance Interface offers a dry-run of stages 1–8 so agents and Studio can ask "would this be allowed?" without side effects.

### 4.3 Cross-execution budgets [PROPOSED]

Execution-scoped budgets live in the execution's state and are checked locally. Tenant or deployment budgets are shared across executions; for these the kernel holds a **leased allowance** from the Global Budget Service (a slice of the shared budget) and reserves against it locally. It requests a new slice when the allowance runs low. This keeps admission local while preventing overspend beyond one slice per kernel node.

### 4.4 Autonomy and policy action keys (RT-14) [PROPOSED — ADR-0037]

Stages 6 and 7 decide against **the same key as stage 4's grant**: one namespaced key per command
(`execution.start`, `artifact.publish`, `model.call`, …), so a grant and a rule about the same action can
never disagree about which action they mean. Each verb AOL authors write in `autonomy { allow <verb> … }`
and `policy { allow <verb> … }` maps to exactly one such key through ADR-0037's table, applied when a
deployment compiles its admission catalog. `start`, `cancel`, `publish`, `step`, `complete` and `fail` are the
kernel's own lifecycle actions and are enforced today. A bare `call` means `model.call` only; a capability
is invoked under a **different** key, `capability.invoke`. A bare `tools` rule covers every capability and is
enforced. A rule for one capability (`call <Capability>`) or for an effect class is not, because the kernel
checks one key for all capabilities. `allocate`, `message <Agent>`, `split depth <= N`, `delegate depth <= N`,
`ask by role <role>` and `run <Command>` are enforced too. `message` without a recipient, `read <Workspace>`
and `write <Workspace>` are accepted but unenforced. `spend` is never an autonomy key: it belongs to the
Budget stage (stage 8, ADR-0007), which enforces the application's money budget and not yet an agent's own
limit. Every accepted but unenforced rule is reported as a deployment warning, never silently dropped.
ADR-0037 is the authoritative mapping table and the place any new verb or admitted command is added. Its
"Enforced today?" column is older than this paragraph.

---

## 5. Event Fabric

### 5.1 Streams [PROPOSED]

| Stream | Content | Order |
|---|---|---|
| Execution stream (one per execution) | All runtime events of that execution | Total order by `sequence` |
| Deployment and tenant streams | Deployment lifecycle, grant and policy changes, budget-level events | Per stream |
| System streams | Host health, lease changes, gateway health, provider incidents | Per stream |
| Application event streams | Events declared by applications and emitted with `emit` (AOL §8.2) | Per execution |

### 5.2 Subscribers [PROPOSED]

- **Internal OS services** (planner, scheduler, quality engine, broker, recovery manager) subscribe by event type and partition.
- **Reactions** are compiled into a subscription table per deployment (AOL §11.1, stage 6). A reaction dispatcher evaluates guards and issues the reaction's commands to the kernel.
- **External consumers** subscribe through the Event API (streaming and webhooks), filtered by tenant permissions. External consumers see only event types and fields their grants allow.

Every subscriber tracks its own position (consumer checkpoint) per stream and resumes from it.

### 5.3 Guarantees (RT-03) [LOCKED — ADR-0016]

| Property | Guarantee |
|---|---|
| Durability | An event exists once its transaction commits; it is never lost afterwards |
| Order within an execution | Total, gap-free order by `sequence`; every subscriber sees an execution's events in that order |
| Order across executions | None guaranteed. Consumers needing cross-execution coordination use commands and correlation IDs, not order |
| Delivery | At-least-once to every subscriber; duplicates are possible and identifiable by event ID |
| Effect | State transitions are effectively-once, because commands carry idempotency keys that the kernel deduplicates (§3.3) |
| Replay | Any subscriber can replay a stream from any retained position; replay delivers the same events in the same order |
| Retention | Execution streams are retained while the execution is live and then for its retention period; checkpoints allow older events to move to cold storage. Audit records are retained separately (§13.4) |
| Latency | Target: events reach internal subscribers in under one second at p99 under normal load. Not a correctness property |

### 5.4 Event schema evolution [PROPOSED]

- Events carry `type` and `typeVersion` (Domain Model §12.3). A new version may add optional fields freely; any other change creates a new version.
- The fabric stores events as they were written. **Upcasters** convert older versions to the current one on read, so consumers handle only current versions.
- Subscribers declare the versions they understand. Publishing an event version no deployed subscriber understands is a deployment-time error.

### 5.5 Back-pressure [PROPOSED]

Subscribers pull at their own rate. A slow subscriber never blocks the kernel; it falls behind, and its lag is a monitored metric. The scheduler and quality engine are latency-sensitive and get dedicated consumer capacity.

---

## 6. OS Services on the Kernel

All of these follow the same pattern: consume events, decide, issue commands.

### 6.1 Planner [PROPOSED]

Reacts to `Objective.Activated`, `WorkItem.Failed`, `QualityGate.Failed` (when remediation asks for replanning), budget and SLO events. It produces `ProposeWorkItem` and `DecomposeObjective` commands. Planning that needs a model call goes through the Inference Gateway under the execution's budget, exactly like an agent. Declared `work` items (AOL §4.6) are expanded by the kernel itself at objective activation and need no planner.

### 6.2 Resource Manager [PROPOSED]

Reacts to work items becoming `Ready`, to profile switch requests and to budget threshold events. It resolves capability requirements (through the Capability Resolution Engine and the ModelLattice adapter), chooses providers and profiles under the dominance rule (Domain Model §9.4), and issues `Allocate` and `ReserveBudget` commands. It receives metered usage from the gateways and issues `CommitUsage`. Optimization algorithms are out of scope here.

### 6.3 Quality Engine [PROPOSED]

Reacts to transitions guarded by gates (`WorkItem.Submitted`, artifact publication, objective satisfaction). It runs evaluators: deterministic ones in a sandbox (§8.6), model-based ones through the Inference Gateway with an allocation that satisfies the gate's independence requirement, human ones by creating review assignments. Evaluation costs are charged to the gated work item's budget, so the cost of quality is part of the cost of the outcome. It stores evidence, issues the gate verdict command, and drives remediation steps (Domain Model §10.5). The Quality Engine is a separate principal from every agent, which is how evaluator independence is enforced at runtime.

### 6.4 Coordination Broker [PROPOSED]

Owns collaboration spaces: membership, interaction log, protocols (turn-taking, quorum, termination) and delegation handshakes. Interactions are appended through kernel commands so that they share the execution's order with everything else. Delivery of interactions to member agents happens through their Collaboration Interface (§8.2).

### 6.5 Recovery Manager [PROPOSED]

Watches host heartbeats, instance step journals, lease changes and stuck states (for example a work item `InProgress` with no living instance). It issues commands to release assignments, restart instances from their last completed step, or move executions to `Recovering`. Details in §10.

---

## 7. Scheduler

### 7.1 Division of responsibility [PROPOSED]

| Service | Decides |
|---|---|
| Planner | **What** work exists |
| Resource Manager | **With what** (which agent, profile, model offering, tool provider) and at what reserved cost |
| Scheduler | **When and where** (queue order, host placement, concurrency) |

### 7.2 Scheduling model [PROPOSED]

- Ready, allocated work enters queues per **resource pool** (Domain Model §8.4): agent capacity per host class, human reviewer pools, evaluator capacity.
- Ordering within a queue considers priority, deadline slack, objective priority and age.
- **Fairness** across tenants and deployments uses weighted fair queuing with per-tenant concurrency caps, so one tenant's burst cannot starve others.
- **Placement** honours constraints: data residency region, isolation tier (§8.6), host capabilities (GPU, network zone), and affinity (place an instance near its working-memory cache or on the host where the agent's previous instance ran).
- **Admission comes first.** The scheduler only schedules work whose assignment has already been admitted. Scheduling never bypasses governance.

### 7.3 Agent instance placement [PROPOSED]

Placing an instance means issuing `InstantiateAgent`, choosing a host and handing the host a **launch descriptor**: agent and execution identity, pinned definition and profile, allocation, resolved grants as a short-lived instance token (§13.2), budget reservation reference, and the instance's step journal position (for resumption).

---

## 8. Agent Hosts and the Agent Execution Environment

### 8.1 Structure [PROPOSED]

An **Agent Host** is a worker process or node that runs many AEEs. Each **AEE** contains:

- the **agent runtime**: the OS's standard reasoning loop, or the agent's `behavior` extension (AOL §4.2),
- the **AEE Supervisor**: a trusted component that implements the eight interfaces, enforces the instance token, meters local usage, writes the step journal and talks to OS services on the agent's behalf.

Agent code never talks to OS services, gateways or the network directly. It talks only to its supervisor.

### 8.2 The eight interfaces (RT-06) [LOCKED — ADR-0015]

| Interface (Charter §9) | Backed by | Main operations | Notes |
|---|---|---|---|
| Reasoning | Inference Gateway | `reason(request)` → response (streaming allowed) | Model chosen by the allocation, not by the agent; usage metered |
| Context | Context Service | `resolve(view)` → immutable `Context` snapshot | Snapshot ID recorded in the journal |
| Memory | Context Service | Read/write working memory; propose promotion | Promotion is a command, may be gated |
| Tool | Tool Gateway | `invoke(capability, args, idempotencyKey)` | Effects checked against autonomy before the call leaves |
| Collaboration | Coordination Broker | Post interactions, read inbox, delegate, request help | Each post is a command |
| Artifact | Artifact Service | Read `Ref<A>`; stage content; publish (command) | Staged content is invisible until publication is admitted |
| Resource | Resource Manager | Remaining budget; request reservation; request profile switch | Requests are commands |
| Governance | Kernel | Issue commands; dry-run admission; read own rejections; request approval | The only route to state change |

### 8.3 Steps (RT-05) [LOCKED — ADR-0014]

An agent instance runs as a sequence of **steps**. One step is one bounded unit of reasoning:

1. resolve context (Context Interface),
2. reason (one or more model calls),
3. act (tool calls, interactions, artifact staging, commands),
4. record the step result and decide: continue, wait, or finish.

Each step has its own budget limit (time, tokens, money, number of calls) derived from the assignment's reservation.

The supervisor writes a **step journal** per assignment, durably and before moving on. The journal belongs to the assignment, not to the instance, so a replacement instance continues the same journal:

| Journal entry | Content |
|---|---|
| Step start | Step number, context snapshot ID, inputs digest |
| Model call | Request digest, allocation, response reference (stored in the Artifact Service or journal store), usage |
| Tool call | Capability, arguments digest, idempotency key, **intent recorded before sending**, outcome when known |
| Command | Command envelope and kernel result |
| Step end | Outcome, working-memory checkpoint reference |

The journal is what makes recovery cheap and correct: completed calls are never repeated, because their results are read back from the journal (§10.3). This is the key difference from deterministic-replay workflow engines: Agent OS does not require agent code to be deterministic; it records what happened instead.

### 8.4 Standard reasoning loop [PROPOSED]

Agents without a `behavior` extension use the OS loop: build the step's context from the agent's views plus its assignment, present the role (trusted `Instruction`) and context (untrusted data segments, AOL §7) to the model, expose the agent's allowed capabilities as tools, and turn the model's tool calls and outputs into Tool, Artifact and Governance operations. The loop is the same for every model; provider differences are handled by the Inference Gateway.

### 8.5 Execution models [LOCKED list, PROPOSED realization]

| Execution model (Charter §9.1) | Host strategy |
|---|---|
| Ephemeral | Instance created per assignment, terminated at completion; default |
| Persistent | Logical agent outlives executions; instances are activated on demand and suspended when idle (no permanent process) |
| Pooled | Pre-warmed AEEs of one definition serve assignments from a queue; each assignment still gets its own instance identity and token |
| Actor-like | One logical agent processes a mailbox of messages serially; at most one active instance at a time |
| Distributed | Instance placed in a different region or installation; same protocol across the network (federation details [OPEN]) |
| Embedded | A restricted AEE inside a customer application through the SDK; supervisor still mediates every call, with the gateways remote |

### 8.6 Isolation tiers (RT-10) [PROPOSED]

| Tier | Mechanism | Used for |
|---|---|---|
| T0 — in-process | Shared host process, managed-runtime isolation | The OS standard reasoning loop and signed standard-library evaluators with `effects none` |
| T1 — sandboxed process / container | Separate process or container, no ambient network, filesystem limited to a scratch volume, resource limits | Application extensions (`behavior`, evaluators, custom capabilities) |
| T2 — micro-VM | Hardware-virtualized sandbox | Untrusted code execution tools (e.g. "run this generated code"), and any tier required by tenant policy |

[ADR-0058](decisions/0058-isolated-commands-and-workspace-files.md) proposes running model-requested commands in a hardened T1 container by default, behind one sandbox port that can also hold T2 backends; its security review (accepted 2026-12-24) requires gVisor for that container on servers and wherever tenants share a deployment.

The tier is computed from the declared effects and permissions of the code (AOL §9.3) and the tenant/environment policy, and the most restrictive applicable tier wins. No tier gives code direct network access: everything external goes through the supervisor and the gateways.

**Extension hosting (resolves AOL Q4, proposed):** .NET extensions run in T1 host processes by default and may run in T0 only when signed by the platform. TypeScript and Python extensions run as T1 sidecar processes that speak the same supervisor protocol. WebAssembly is the preferred target for `effects none` evaluators in a later release, because it offers strong isolation at low cost.

---

## 9. Gateways (RT-07)

### 9.1 Why gateways [LOCKED — ADR-0015]

Model and tool calls are where money is spent, where data leaves the system and where credentials are needed. Putting them behind two gateways means:

- agent code and AEEs never hold provider credentials or tool secrets,
- usage is metered at the single place it happens and committed to budgets,
- residency, egress and provider policies are enforced uniformly,
- provider-specific protocols stay out of the domain (Charter §11.3).

### 9.2 Inference Gateway [PROPOSED]

- Accepts reasoning requests only with a valid allocation reference and instance token.
- Routes to **provider adapters** using connection information resolved from the environment's `Provider` objects and ModelLattice projections. Connection resolution is done by the Resource Manager; the gateway only executes.
- Applies the `ModelBinding` fallback chain for transport failures and provider outages (retry, then fallback offering). Quality-driven escalation is not the gateway's job; it is a remediation decision made by the Quality Engine.
- Meters tokens, calls, latency and cost and reports them to the Resource Manager; enforces the step's remaining budget and stops a streaming response that would exceed a hard limit.
- Response caching is **off by default** and allowed only where policy permits it, because cached reasoning changes the cost and independence assumptions of gates.
- **Implemented so far (2026-12-18):** two provider adapters behind `IInferenceGateway`: `OpenAiCompatibleInferenceGateway` (Chat Completions: OpenAI, OpenRouter, Azure OpenAI, Ollama, vLLM, …) and `AnthropicMessagesInferenceGateway` (native Anthropic Messages; ADR-0049). `RoutedInferenceGateway` picks the adapter from each offering's `adapter` field in the connections file (`openai-compatible` by default, or `anthropic-messages`). Until the Resource Manager resolves connections, that file stands in for the environment's `Provider` objects: `apiBaseUrl`, `modelId`, and the **name** of the environment variable that holds the key. The file never holds a key, and the key goes only over https or to this machine. Token counts and configured prices report cost when present. Transport failures advance a binding's fallback chain as a new admitted model call (ADR-0048). Every failure other than the caller's cancellation is a failed model call, so the execution stays resumable (§10). Not yet built: allocation references, Resource Manager metering feedback to ModelLattice, and a native Gemini adapter.

### 9.3 Tool Gateway [PROPOSED]

- Invokes capabilities provided by tools: MCP servers (as an MCP client), HTTP/OpenAPI services, native functions and enterprise services.
- Injects credentials from the secrets store at call time; the caller never sees them (Domain Model §11.3).
- Re-checks the capability's effect class against the instance token before sending.
- Passes idempotency keys to tools that support them, and records each call's outcome to the step journal through the supervisor.
- Enforces egress allow-lists, rate limits and per-tool quotas.

---

## 10. Durable Execution and Recovery

### 10.1 Failure model [PROPOSED]

| Failure | Detection | Recovery |
|---|---|---|
| Agent host or AEE crash | Missed heartbeat; supervisor stream closed | Instance restarted on another host from its journal (§10.3) |
| Kernel node crash or partition | Lease expiry | Another node takes the lease (new epoch) and loads current state; stale writes are fenced |
| State store failover | Store health | Kernel pauses admission until the store is writable; no state lost after commit |
| Event Fabric outage | Relay errors | Events stay in the outbox; publication resumes; consumers continue from checkpoints |
| Model provider outage | Gateway errors | Fallback chain (§9.2); if exhausted, the step fails and remediation or retry policy applies |
| Tool call with unknown outcome | Crash or timeout after intent recorded, before outcome | Reconciliation (§10.4) |
| Poison command or event | Repeated processing failure | Moved to a dead-letter record, execution flagged; never silently skipped |
| Region loss | Region health | Executions pinned to that region wait or fail over per residency policy (multi-region details [OPEN]) |

### 10.2 Checkpoints [PROPOSED]

A checkpoint records: the execution's state at sequence N (cheap, because state is stored directly, §3.5), the step journal positions of all live instances, and references to their working-memory snapshots. Checkpoints are taken periodically, at objective boundaries, before suspension and before any irreversible effect. Older events behind a checkpoint can move to cold storage without affecting recovery.

### 10.3 Instance recovery [PROPOSED]

1. The Recovery Manager detects the lost instance and issues a restart command (admitted like any other).
2. The lost instance is marked `Terminated` (reason `failed`), and the scheduler places a new instance of the **same logical agent** (Domain Model DM-01) with a new instance identity and token. Suspend/resume of a healthy instance keeps its identity (Domain Model §12.2); only replacement after a failure creates a new one.
3. The new supervisor loads the assignment's journal. Completed steps are not re-run. The interrupted step resumes: journaled model responses and tool outcomes are reused, and calls with no journaled outcome are handled according to their effect class.
4. Working memory is restored from the last step-end checkpoint.

| Interrupted call | Action on recovery |
|---|---|
| Model call, response journaled | Reuse response |
| Model call, no response journaled | Re-issue (cost is accepted; it was never received) |
| Tool call, effect `none` / `read.*` | Re-issue |
| Tool call, write, tool supports idempotency keys | Re-issue with the same key |
| Tool call, write, no idempotency support | Reconcile (§10.4) |
| Command | Re-issue with the same idempotency key; the kernel deduplicates |

### 10.4 Unknown outcomes (RT-13) [LOCKED — ADR-0014]

A write to an external system whose outcome is unknown is never blindly retried, because that can duplicate a payment, an email or a ticket. Instead:

1. If the capability declares a **status query** (a companion read capability that can check whether the effect happened), the runtime calls it and records the result.
2. Otherwise the call is marked `uncertain`, the step is suspended and an `Approval.Requested` (or a remediation path declared by the application) asks a human or policy to decide.

Capabilities with `irreversible` effects (AOL §4.4) SHOULD declare a status query; policy MAY require it.

### 10.5 Execution recovery [PROPOSED]

When a kernel node is lost, the new owner loads current state (already durable) and marks the execution `Recovering` only if instances or in-flight commands need attention; otherwise it simply continues. The `Recovering` state (Domain Model §12.1) exists so that observers can see recovery happening, not because state needs to be rebuilt from scratch.

### 10.6 Application version changes (RT-12, resolves Domain Model Q2) [LOCKED — ADR-0002]

- A running execution always stays on its pinned application version (Domain Model §2.4).
- To move work to a new version, a user (or policy) starts a **new execution** on the new version. It may be **seeded** from a checkpoint of the old one: accepted artifacts and selected knowledge are carried over by reference; in-progress work items are not.
- The old execution is then cancelled or allowed to finish. Both remain fully auditable.
- In-place migration (transforming live state to a new version's model) is not supported in v1 and would need its own ADR.

---

## 11. Time, Timers and Deadlines (RT-11) [LOCKED — ADR-0014]

- Deadlines, retry back-off, approval timeouts, maintenance-objective checks (`check every 1 day`) and lease expiry are **durable timers** stored with the execution's state and created by commands.
- A timer service fires due timers as `FireTimer` commands to the owning kernel node, which emits `Timer.Fired` and applies the timer's transition. Timers survive restarts and fire at least once; the receiving transition is idempotent.
- **Implemented 2026-12-18 [PROPOSED — [ADR-0050](decisions/0050-durable-timers.md)]:** `SetTimer`, `CancelTimer` and `FireTimer`, the timer service in the API host, and the `wallTime` budget as a deadline that fails its execution. Retry back-off, approval timeouts and periodic checks do not use timers yet.
- Time is an explicit input: events carry `occurredAt`, and guards read time from events, never from an ambient clock (AOL §6.1). This keeps admission decisions reproducible during audit.
- **Retry limit for a model call [PROPOSED; count implemented 2026-12-16].** A model call that kept failing used to
  leave its execution `Running` forever, because every resume called the model again (design review 2026-11-30,
  build plan §12; DevWeave `AOS-REQ-RETRY-LIMIT`). Each failed attempt is now an admitted
  `RecordModelCallFailure` command: it counts the attempt on the call's journal entry, keeps the last reason, and
  emits `ModelCall.Failed`. Once the count reaches the limit (default 3), the runner issues `FailExecution`, so the
  execution ends `Failed` (Domain Model §12.1), and a resume after the last attempt never calls the model again.
  No timer is needed for this, because AgentOS retries only when a run is resumed, never on a schedule.
  **Still open:** back-off between *automatic* retries, which can now use the durable timers above; and making the limit
  an admitted, policy-overridable setting (ADR-0004). Today it is a host setting, not declared in AOL.

---

## 12. Distribution and Deployment Topology

### 12.1 Topologies [PROPOSED]

How each topology is packaged and installed is proposed in [ADR-0054](decisions/0054-how-agent-os-is-distributed.md).

| Topology | Shape | Use |
|---|---|---|
| Local | One process: kernel, services, a T0/T1 host and gateways; embedded PostgreSQL or a local instance; local object storage | `aos run --local`, tests, development |
| Single-region cluster | Kernel shards, services and hosts as separate scalable services; PostgreSQL (HA); object storage | Managed SaaS and self-hosted production |
| Split planes | Control plane in Agent OS SaaS; execution plane in the customer's cloud or data centre | Hybrid and data-residency-sensitive deployments |
| Multi-region | One execution plane per region; executions pinned to a region by residency policy; control plane global | Large SaaS; federation is a later step |
| Embedded | Restricted AEE inside a host application, remote kernel and gateways | Selected embedded scenarios (Charter §12.4) |

### 12.2 Control-plane independence (RT-08) [PROPOSED]

The execution plane caches everything it needs to keep running: pinned CSMs, compiled policy bundles, grant sets, ModelLattice projections used by active allocations, and its budget allowances (§4.3). If the control plane is unavailable, running executions continue and new executions of already-active deployments can start; only control-plane operations (publishing, new deployments, policy changes, new grants) wait. Policy and grant **revocations** are pushed with priority when connectivity returns, and administrators can set a maximum cache age after which the execution plane stops admitting new agent-origin commands.

### 12.3 Deployment overrides (resolves AOL Q7, proposed) [PROPOSED]

Deployment configuration is a typed **override document** submitted through the Deployment API. It may only set values the application declared with `config`, bind `requires` entries (sources, roles, providers) and tighten (never loosen) budgets and policies. The Deployment Service validates it against the CSM. Tooling may let developers write it as an AOL overlay file, but the API document is the canonical form, so the CSM is never edited per environment.

---

## 13. Tenancy, Identity and Security in the Runtime

### 13.1 Tenant isolation [PROPOSED]

- **Data:** every row carries a tenant ID enforced by the store (row-level security or schema/database per tenant, selectable per deployment tier); artifact content is encrypted with per-tenant keys.
- **Compute:** an AEE never serves two tenants; pooled AEEs are pooled per tenant.
- **Network:** egress only through gateways; gateway policies are per tenant and per environment.

### 13.2 Instance tokens [PROPOSED]

Each agent instance receives a short-lived, execution-bound token encoding its agent principal, instance ID, execution, effective grants digest and expiry. The supervisor presents it on every call. Revoking a grant invalidates the digest, so the next call is re-authorized against current grants; instances do not keep authority they have lost.

### 13.3 Secrets [PROPOSED]

Secrets live in a secrets store referenced by binding name. Only gateways (and T1 extension sandboxes that declare a specific secret binding and are permitted it) can resolve them, and only at call time. Secrets never appear in events, journals, context or artifacts; the gateways redact them from recorded requests.

### 13.4 Audit [PROPOSED]

Audit records (Domain Model §11.6) are written in the same transaction as the commands they describe and copied to an append-only audit store in the control plane. Records are **hash-chained** per tenant, so tampering or deletion is detectable. Agents have no interface that can write, alter or disable audit.

---

## 14. Observability

- **Tracing.** Every command and event carries `correlationId` and `causationId`; these map onto distributed traces (OpenTelemetry-compatible). One execution is one trace tree: commands, admission decisions, steps, model calls, tool calls and gate evaluations are spans.
- **Cost attribution.** Every metered unit is attributed to tenant, deployment, execution, objective, work item, agent and step, so the total cost of an outcome (Charter §14.4) is a query, not an estimate.
- **Explain API.** For any agent action the runtime can return: the context snapshot it saw, the allocation (model, profile, why), the commands it issued, the admission decisions and matching rules, and any gate evaluations with evidence. This is the "observable, governable and reproducible" success criterion (Charter §18.10).
- **Replay views.** Because events, journals and context snapshots are recorded, Studio can replay an execution's timeline exactly as it happened, which also feeds the future Simulation Laboratory (Charter §14.7).
- **Health metrics.** Kernel command latency, admission rejection rates by stage, outbox lag, subscriber lag, queue depth per pool, host utilization, gateway error and fallback rates, budget burn rates.

---

## 15. Ports, Technology and FlowOS (RT-09)

### 15.1 Ports [LOCKED — ADR-0017]

| Port | Contract | MVP implementation | Scale options (ADR needed) |
|---|---|---|---|
| State store | Transactions, fencing, row-level tenancy | PostgreSQL | PostgreSQL with partitioning; distributed SQL |
| Event log & outbox | Append per execution, outbox rows | PostgreSQL tables | Same, with archival to object storage |
| Event Fabric | Partitioned pub/sub, consumer checkpoints, replay | PostgreSQL-backed (outbox + polling/notifications) | A dedicated log-based broker |
| Artifact store | Content-addressed blobs, per-tenant encryption | S3-compatible object storage (local: filesystem) | Same |
| Step journal | Append per instance; large payloads by reference | PostgreSQL + object storage | Same, or a dedicated log store |
| Timer service | Durable timers delivered as commands | PostgreSQL table + poller | Same, sharded |
| Secrets | Resolve by binding name at call time | Platform secrets store or cloud KMS-backed vault | Customer-provided vaults |
| Host provisioning | Start/stop AEEs at a tier | Local processes / containers | Container orchestrator; micro-VM pool |

Running the MVP entirely on PostgreSQL plus object storage keeps the first runtime operationally simple and keeps the transactional guarantees (§3.4) trivially true. A dedicated broker is introduced only when measured load requires it.

### 15.2 Build or adopt a durable-execution engine [LOCKED — ADR-0036]

The step journal (§8.3), instance recovery (§10.3) and durable timers (§11) are **built on the kernel** and its PostgreSQL store, following the library-in-your-own-database pattern (as DBOS does) rather than running a separate workflow server. The deciding reason is a single source of truth: every external engine keeps its own durable history beside the kernel's execution state, which would reintroduce the dual-write problem ADR-0003 rules out. Temporal, Durable Task, DBOS, pg_durable and others were evaluated (ADR-0036). A toy-scale fault-injection harness has already run and passed 10/10 scenarios, catching and fixing a real duplicate-effect bug on the way (spikes/durable-execution-spike/SPIKE-FINDINGS.md); the full-scale version against the real kernel still runs before Phase 4 completes. If that fails, an external engine may be reconsidered **only** as an implementation of the journal and timer ports.

### 15.3 FlowOS reuse [LOCKED constraint, PROPOSED approach]

FlowOS components are candidates to implement ports (event infrastructure, state machines, persistence, long-running process management). They may be used **behind** a port only. No FlowOS type, schema or API may appear in the Agent OS domain, the kernel's command and event contracts, the AEE interfaces or the public APIs. Each reuse is recorded in an ADR with a fallback plan.

### 15.4 Implementation language [PROPOSED]

Kernel, services, supervisor and gateways in .NET, consistent with the SDK family (Charter §12.2, §16). The supervisor protocol is language-neutral (a versioned RPC schema) so that non-.NET extensions and future hosts are first-class.

---

## 16. Runtime MVP Subset

Aligned with the domain model and language MVP subsets (Domain Model §14.1, AOL §13).

- Local and single-region topologies only; one kernel node per deployment is acceptable, but leases and fencing are implemented from the start.
- PostgreSQL for state, event log, outbox, journal and timers; object storage (or filesystem) for artifacts.
- Full admission pipeline except approval routing (approvals deferred with `require approval`).
- Event Fabric on PostgreSQL; internal subscribers and the reaction dispatcher; Event API streaming for external observers.
- Planner limited to expanding declared work and agent-proposed splits.
- Resource Manager with ModelLattice resolution, single-currency budgets, profile switching.
- Quality Engine with deterministic and model evaluators.
- Agent hosts with T0 (standard loop) and T1 (.NET extensions as sandboxed processes); ephemeral execution model only.
- Inference Gateway with at least two provider adapters and fallback; Tool Gateway with MCP client and HTTP tools.
  **Status (2026-12-16):** one real adapter exists, OpenAI-compatible (§9.2), selected with
  `aos run --local --providers` or the API's `AGENTOS_PROVIDERS` (DevWeave `AOS-W-PROVIDER-ADAPTER`).
  Still missing for this item: a second adapter and the fallback chain between them (see
  [05-resource-quality.md §19 Q11](05-resource-quality.md)).
- Step journal, instance recovery, kernel failover by lease, checkpoints, reconciliation via status query or suspension.
- Tracing, cost attribution and a first Explain API.

This set demonstrates every runtime item in the charter's MVP scope (Charter §15.1, items 5–12).

---

## 17. Open Questions

| # | Question | Resolve in |
|---|---|---|
| Q1 | Build durable step execution on the kernel or adopt an existing durable-execution engine? | Resolved by [ADR-0036](decisions/0036-durable-execution-built-on-kernel.md): build on the kernel; toy-scale spike passing, real-scale spike before Phase 4 completes |
| Q2 | Which log-based broker (if any) replaces the PostgreSQL-backed fabric at scale, and at what measured load | ADR when load data exists |
| Q3 | Sub-partitioning very large executions (per objective or per space) while keeping the consistency model | Runtime v0.2 |
| Q4 | Multi-region failover for executions whose residency allows it | Runtime v0.2 |
| Q5 | Cross-installation execution (distributed agents, federation protocol, trust) | Federation design |
| Q6 | Live migration of running instances between hosts (beyond suspend/resume) | After MVP |
| Q7 | Policy for model response caching and its interaction with gate independence | Resource & Quality Architecture — proposed in [05-resource-quality.md §13](05-resource-quality.md) |
| Q8 | Context Service storage design (vector index, working-memory store) and its consistency with execution state | Context OS Architecture — proposed in [04-context-os.md §6.1, §10.3](04-context-os.md) |
| Q9 | Human task UX and routing (review assignments, approvals) as a runtime surface | Developer Experience design |
| Q10 | Exact supervisor RPC protocol and its versioning | Runtime Protocol Specification |
| Q11 | Maximum cache age and behaviour of the execution plane during long control-plane outages | ADR with security review |
| Q12 | Data retention defaults for events, journals, model responses and context snapshots, per jurisdiction | Security & Compliance design |
| Q13 | How an application declares its model-call retry limit (today a host setting, default 3), and the back-off schedule between automatic retries once durable timers exist (§11) | AOL syntax for the limit; back-off with the timer service (M3); DevWeave `AOS-REQ-RETRY-LIMIT` |

---

## 18. Traceability

| Requirement | Where addressed |
|---|---|
| Charter §3 Logical kernel with dedicated execution environments | §2, §3, §8 |
| Charter §3 Authoritative state with durable event history | §3.4, §3.5 |
| Charter §8.2 Event Fabric capabilities | §5 |
| Charter §8.4 Idempotency, duplicates, concurrency control, recovery | §3.2, §3.3, §5.3, §10 |
| Charter §9 AEE interfaces | §8.2 |
| Charter §9.1 Execution models; no permanent process required | §8.5 |
| Charter §9.2 Runtime components | §2.2 |
| Charter §10.3 Cost never overrides mandatory quality | §6.2, §9.2 (no quality escalation in gateway) |
| Charter §11.3 Connection resolution separate from inference | §9.2 |
| Charter §12.4 Independent control and execution planes | §2.1, §12.2 |
| Charter §13 Isolation, secrets, audit, observability | §8.6, §13, §14 |
| Charter §14.4 Total cost of outcome | §14 cost attribution |
| Charter §16 FlowOS independence | §15.3 |
| Domain Model DM-01 Logical agent vs instance | §8.5, §10.3 |
| Domain Model DM-04 Execution consistency boundary | §3.2 |
| Domain Model DM-05 Admission | §4 |
| Domain Model DM-07 Independent gates | §6.3 |
| Domain Model DM-08 Reserve/commit budgets | §4.1 stage 8, §4.3, §6.2 |
| Domain Model Q2 Version migration | §10.6 |
| Domain Model Q9 Ordering, delivery, replay, schema evolution | §5.3, §5.4 |
| AOL AOL-07 Reactions through admission | §5.2 |
| AOL Q4 Extension hosting | §8.6 |
| AOL Q7 Deployment overrides | §12.3 |
