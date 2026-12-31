# Agent OS — Domain Model Specification

| Field | Value |
|---|---|
| Version | 0.2 (Draft; core decisions locked) |
| Date | 28 November 2026 |
| Status | Draft for architecture review |
| Baseline | [Architecture & Vision Charter v1.0](00-charter.md) |
| Roadmap phase | Phase 1 — Domain Architecture |
| Feeds | AOL Language Architecture, Runtime Architecture, Context OS, Resource & Quality Architecture, SDKs |

---

## 0. How to Read This Document

### 0.1 Purpose

This document formalizes the Agent OS object model introduced in Charter §5. It defines the core domain objects, their identities, ownership, relationships, invariants and lifecycles. It is the shared vocabulary for the language (AOL), the runtime, the SDKs and the public APIs.

It is a **domain** specification. It does not define AOL syntax, storage schemas, wire protocols, algorithms or deployment topology. Where examples use syntax, it is illustrative only.

### 0.2 Status markers

Every normative section carries one of these markers so that brainstorming does not silently become a constraint (Charter, preamble).

| Marker | Meaning |
|---|---|
| **[LOCKED]** | Restates a locked charter decision (Charter §3). Changing it requires an ADR. |
| **[PROPOSED]** | A modeling decision introduced by this document. Expected to hold, but open to review until this document reaches v1.0. |
| **[OPEN]** | Deliberately undecided. Listed in §15 with the document that will resolve it. |
| **[LOCKED — ADR-NNNN]** | The decision recorded in that ADR is locked. Detail in the section beyond the ADR's decision text stays proposed and may be refined without an ADR, provided it does not contradict the ADR. |

### 0.3 Normative language

"MUST", "MUST NOT", "SHOULD" and "MAY" are used in the RFC 2119 sense, and only inside invariants and rules.

### 0.4 Modeling decisions (summary)

These are the load-bearing choices of this document. Each is explained where it is introduced.

| ID | Decision | Section | Status |
|---|---|---|---|
| DM-01 | Three-tier identity: **Definition → Logical Entity → Instance** | §2.2 | LOCKED — [ADR-0001](decisions/0001-three-tier-identity.md) |
| DM-02 | Published definitions are immutable; change means a new version | §2.4 | LOCKED — [ADR-0002](decisions/0002-immutable-definitions-and-version-pinning.md) |
| DM-03 | Objects reference across aggregates by identity, never by containment | §2.5 | LOCKED — [ADR-0002](decisions/0002-immutable-definitions-and-version-pinning.md) |
| DM-04 | The **Execution** is the consistency boundary for runtime state | §2.6 | LOCKED — [ADR-0003](decisions/0003-execution-consistency-and-single-owner.md) |
| DM-05 | Agents change authoritative state only through **admitted commands** | §2.7 | LOCKED — [ADR-0004](decisions/0004-admission-of-all-state-changes.md) |
| DM-06 | Permissions are default-deny; delegation can never widen authority | §11 | LOCKED — [ADR-0005](decisions/0005-default-deny-and-non-widening-delegation.md) |
| DM-07 | Mandatory quality gates require an evaluator independent of the producer | §10 | LOCKED — [ADR-0006](decisions/0006-quality-dominance-and-independent-gates.md) |
| DM-08 | Budgets are hierarchical, multi-dimensional and use reserve/commit | §8.5 | LOCKED — [ADR-0007](decisions/0007-hierarchical-reserve-commit-budgets.md) |
| DM-09 | `Model` and `ModelOffering` are local projections of ModelLattice | §8.2 | LOCKED — [ADR-0008](decisions/0008-modellattice-anti-corruption-layer.md) |
| DM-10 | Artifact versions are immutable and content-addressed | §7.4 | LOCKED — [ADR-0009](decisions/0009-immutable-content-addressed-artifacts.md) |
| DM-11 | Hard constraints and mandatory gates dominate any objective function | §9 | LOCKED — [ADR-0006](decisions/0006-quality-dominance-and-independent-gates.md) |

### 0.5 Revision history

| Version | Changes |
|---|---|
| 0.1 | Initial draft |
| 0.2 | DM-01 to DM-11 locked by ADR-0001 to ADR-0009; status column and markers added |

---

## 1. Domain Overview

### 1.1 Bounded contexts

The charter's ten object families map to bounded contexts. Each context owns its objects and their invariants; other contexts refer to them by identity.

| Bounded context | Charter family | Aggregate roots | Primary plane (Charter §4) |
|---|---|---|---|
| Application | Application | `AgentApplication`, `Environment`, `Deployment` | Intent & Application |
| Intelligence | Intelligence | `AgentDefinition`, `Agent`, `Capability` | Intelligence & Planning |
| Work | Work | `Objective` (within Execution) | Intelligence & Planning |
| Collaboration | Collaboration | `CollaborationSpace` | Intelligence & Planning |
| Knowledge | Knowledge | `ContextSpace`, `Artifact`, `KnowledgeSource` | Context & Knowledge |
| Resources | Resources | `Provider`, `Tool`, `Budget`, `ResourcePool` | Resource & Optimization |
| Optimization | Optimization | `OptimizationProfile`, `Allocation` | Resource & Optimization |
| Quality | Quality | `QualityContract`, `Evaluator`, `QualityGate` | Quality & Governance |
| Governance | Governance | `Policy`, `PermissionGrant`, `Approval`, `AuditRecord` | Quality & Governance |
| Runtime | Runtime | `Execution`, `AgentInstance`, `Checkpoint` | Execution & Runtime |

Identity, tenancy, eventing and versioning are **shared kernel** concepts used by all contexts (§2, §12).

### 1.2 Relationship overview

```mermaid
classDiagram
    direction LR
    AgentApplication "1" *-- "many" ApplicationVersion
    ApplicationVersion "1" o-- "many" AgentDefinition
    ApplicationVersion "1" o-- "many" ObjectiveDefinition
    ApplicationVersion "1" o-- "many" QualityContract
    ApplicationVersion "1" o-- "many" Policy
    Deployment "many" --> "1" ApplicationVersion : pins
    Deployment "many" --> "1" Environment : targets
    Deployment "1" *-- "many" Execution
    Execution "1" *-- "many" Objective
    Objective "1" *-- "many" WorkItem
    Objective "0..1" o-- "many" Objective : sub-objectives
    WorkItem "1" *-- "many" Assignment
    WorkItem "many" --> "many" WorkItem : Dependency
    Assignment "many" --> "1" Agent
    Agent "many" --> "1" AgentDefinition : realizes
    Agent "1" o-- "many" AgentInstance : activations
    AgentInstance "many" --> "1" Execution : runs in
    CollaborationSpace "1" *-- "many" Membership
    Membership "many" --> "1" Agent
    Artifact "1" *-- "many" ArtifactVersion
    WorkItem "1" --> "many" ArtifactVersion : produces
    QualityGate "many" --> "1" QualityContract : enforces
    QualityGate "1" --> "many" Evaluation : yields
    Evaluation "1" *-- "many" Evidence
    Budget "0..1" o-- "many" Budget : sub-budgets
```

### 1.3 Three layers

Every object belongs to exactly one layer. Keeping them apart is what makes applications reproducible and executions recoverable.

| Layer | What it holds | Mutability | Examples |
|---|---|---|---|
| **Definition** | Authored intent, packaged and versioned | Immutable once published | `ApplicationVersion`, `AgentDefinition`, `ObjectiveDefinition`, `QualityContract`, `Policy` |
| **Operational** | Long-lived managed things in an installation | Mutable through commands, audited | `Environment`, `Deployment`, `Agent` (persistent), `Provider`, `Budget`, `PermissionGrant`, `KnowledgeSource` |
| **Runtime** | State of a specific execution | Mutable through admitted commands; every change emits an event | `Execution`, `Objective`, `WorkItem`, `AgentInstance`, `Evaluation`, `Checkpoint` |

---

## 2. Foundational Modeling Rules

### 2.1 Identity [PROPOSED]

Two kinds of identifier exist:

| Kind | Used for | Form (illustrative) | Properties |
|---|---|---|---|
| **Qualified name** | Definitions and reusable components | `acme.research/ReportWriter@1.4.0` | Human-readable, namespaced, semantically versioned, stable across installations |
| **Object ID** | Operational and runtime objects | `exe_01JD4K9…` (type prefix + time-sortable unique ID) | Opaque, globally unique, never reused, type-prefixed for safety |

Rules:

- An object ID MUST be unique across tenants and installations (required for federation, Charter §14.8).
- An object ID MUST NOT encode mutable facts (name, owner, status).
- Every object carries its **tenant** identity. Cross-tenant references are forbidden except through federation contracts (OPEN, §15 Q11).

### 2.2 Definition → Logical Entity → Instance (DM-01) [LOCKED — ADR-0001]

The charter requires that "agent identity must remain distinct from agent instance identity" and that "a durable logical agent identity may have execution instances created only when required" (Charter §7.1, §9.1). This document generalizes that into three tiers and applies it wherever it is needed.

| Tier | Agent example | Lifetime | Owns |
|---|---|---|---|
| **Definition** | `AgentDefinition` `acme.research/Analyst@2.1.0` | Forever (immutable) | Type: capabilities, autonomy boundary, context needs, model requirements |
| **Logical entity** | `Agent` "Analyst of execution exe_…", or the persistent "Acme Support Agent" | Scoped to an execution or long-lived | Identity as a principal, memory, permissions, assignments, reputation/history |
| **Instance** | `AgentInstance` `ain_…` | One activation (seconds to days) | Process/host binding, working state, consumed resources |

Consequences:

- Permissions, memory, assignments and audit trails attach to the **logical entity**, never to an instance. An instance acts *as* its agent.
- A logical agent MAY have zero instances (dormant), one, or several concurrent instances when its definition allows it (pooled/actor models, Charter §9.1).
- Restarting, migrating or recovering an instance MUST NOT change the logical agent's identity.

The same pattern applies with fewer tiers elsewhere: `ObjectiveDefinition → Objective`, `CollaborationSpaceDefinition → CollaborationSpace`, `QualityGateDefinition → QualityGate`.

### 2.3 Ownership and scope hierarchy [PROPOSED]

```
Tenant
 ├── AgentApplication ── ApplicationVersion (definitions)
 ├── Environment
 ├── Provider, Tool, KnowledgeSource, ResourcePool, Agent (persistent)
 └── Deployment (ApplicationVersion × Environment)
      └── Execution
           ├── Objective ── WorkItem ── Assignment
           ├── Agent (execution-scoped) ── AgentInstance
           ├── CollaborationSpace ── Membership, Interaction, Delegation
           ├── ContextSpace (execution-scoped), Artifact
           ├── Budget (execution-scoped), Allocation
           ├── QualityGate ── Evaluation ── Evidence
           └── Checkpoint
```

Deleting or archiving a scope archives everything it owns. Audit records and published artifact versions are retained according to retention policy regardless of scope archival.

Whether an intermediate organizational scope (workspace, project, team) sits between Tenant and AgentApplication is **[OPEN]**.

### 2.4 Versioning and immutability (DM-02) [LOCKED — ADR-0002]

- Definition objects are versioned with semantic versions. A **published** version MUST NOT change. Corrections produce a new version.
- A `Deployment` pins exactly one `ApplicationVersion`; an `Execution` inherits that pin for its entire life. Upgrading a running execution is an explicit migration (OPEN, Runtime Architecture).
- Operational objects use optimistic concurrency: every mutation carries the expected revision number.
- Runtime objects are versioned implicitly by the execution's event sequence (§12).

### 2.5 References (DM-03) [LOCKED — ADR-0002]

- Objects inside one aggregate MAY hold each other directly. Objects in different aggregates reference each other **by identity only** (DM-03).
- A reference to a definition MUST be either **pinned** (`@1.4.0`) or a **range** (`@^1.4`). Ranges are resolved to a pinned version at packaging time and recorded in the package lock, so execution never sees an unresolved range.
- A reference to an artifact MUST identify either a specific `ArtifactVersion` or an explicit "latest accepted" selector that is resolved and recorded at read time (for provenance).

### 2.6 Consistency boundaries (DM-04) [LOCKED — ADR-0003]

- The `Execution` is the unit of strong consistency for runtime state: objectives, work items, assignments, gate status and execution-scoped budgets of one execution are updated transactionally relative to each other, with a single ordered event sequence.
- Across executions and across bounded contexts, consistency is **eventual**, achieved through events.
- Tenant-level budgets and shared resource pools are the main exception that needs cross-execution coordination; they use reservations (§8.5).

### 2.7 Commands, events and admission (DM-05) [LOCKED — ADR-0004]

The charter locks the separation of events and commands (Charter §8.1) and bounded autonomy (P5). This document defines how they meet:

1. Every change to authoritative state is caused by a **Command**.
2. Commands come from four origins: `application` (declared policy/reaction), `agent`, `human`, `system` (OS services such as the planner or recovery manager).
3. Every command passes **admission**: authentication of the issuing principal, permission check, autonomy-boundary check, policy evaluation, budget check and state validity check.
4. An admitted command produces one or more **Events** and a state transition. A rejected command produces a `CommandRejected` event with a reason.
5. Agents never write state directly. An agent that "decides" to split work, delegate, or publish a result issues a command; the OS decides whether it takes effect.

This is the mechanism that makes "agents propose, the OS governs" concrete and auditable.

---

## 3. Application Context

### 3.1 AgentApplication [PROPOSED]

The named, versioned unit of development and deployment (Charter §7).

| Attribute | Description |
|---|---|
| `name` | Qualified name, e.g. `acme.research/MarketReport` |
| `owner` | Tenant and owning principal |
| `versions` | Ordered `ApplicationVersion`s |

### 3.2 ApplicationVersion [PROPOSED]

An immutable snapshot of a complete application specification; the content of an `.aopkg` package (Charter §7.2).

| Attribute | Description |
|---|---|
| `version` | Semantic version |
| `objectives` | `ObjectiveDefinition`s (entry-point objectives are marked) |
| `agents` | `AgentDefinition`s, defined locally or imported by qualified name |
| `collaborations` | `CollaborationSpaceDefinition`s |
| `contexts` | `ContextSpaceDefinition`s and `ContextPolicy`s |
| `artifactTypes` | `ArtifactType` schemas |
| `quality` | `QualityContract`s, `QualityGateDefinition`s, `RemediationPolicy`s |
| `resources` | Resource requirements, `OptimizationProfile`, default budget template |
| `policies` | Governance and security policies |
| `reactions` | Declarative event subscriptions (Charter §8.3) |
| `extensions` | References to imperative extension modules, with declared entry points and required permissions |
| `dependencies` | Imported components with pinned versions (lock) |
| `inputs` / `outputs` | Typed parameters accepted at execution start and results returned |
| `requiredCapabilities` | Capabilities the target environment must be able to resolve |

**Lifecycle**

| State | Meaning | Exit |
|---|---|---|
| `Draft` | Being authored; mutable | → `Validated` |
| `Validated` | Compiled and statically checked (types, references, policy consistency) | → `Published`, → `Draft` |
| `Published` | Immutable and deployable | → `Deprecated` |
| `Deprecated` | Deployable with warning; no new deployments by default | → `Withdrawn` |
| `Withdrawn` | Not deployable; existing executions continue or are stopped per policy | terminal |

**Invariants**

- A `Published` version MUST compile against the AOL version and the component versions recorded in its lock.
- Every capability, agent, artifact type, contract and policy it references MUST be resolvable at validation time, except `requiredCapabilities`, which are resolved per environment at deployment.

### 3.3 Environment [PROPOSED]

A named target into which applications are deployed (e.g. `dev`, `staging`, `prod`, `customer-eu-onprem`). It binds abstract requirements to concrete infrastructure: available providers and tools, knowledge sources, secrets scopes, execution hosts, data-residency rules and default policies. Environment-level policies are combined with application policies; the most restrictive wins (§11.5).

### 3.4 Deployment [PROPOSED]

The binding of one `ApplicationVersion` to one `Environment`, together with configuration overrides permitted by the application (budgets, model preferences, approvers).

| State | Meaning |
|---|---|
| `Pending` | Requirements being resolved against the environment |
| `Active` | Accepts new executions |
| `Draining` | Accepts no new executions; running ones continue |
| `Retired` | No executions remain; terminal |
| `Failed` | Requirements could not be satisfied; terminal |

**Invariant:** a deployment becomes `Active` only when every `requiredCapability` resolves to at least one permitted provider in the environment.

---

## 4. Intelligence Context

### 4.1 AgentDefinition [PROPOSED]

The type of an agent (Charter §5.1 "Agent", definition tier).

| Attribute | Description |
|---|---|
| `name` | Qualified name and version |
| `role` | Natural-language and structured statement of responsibility |
| `provides` | Capabilities this agent offers to others (§4.4) |
| `requires` | Capabilities it needs (tools, models, other agents), as requirements, not concrete bindings |
| `autonomy` | `AutonomyBoundary` (§4.3) |
| `contextNeeds` | Declared `ContextView` requirements (§7.2) |
| `modelBinding` | `ModelBinding` (§4.5) |
| `executionModel` | `ephemeral` \| `persistent` \| `pooled` \| `actor` \| `embedded` (Charter §9.1). Default `ephemeral` |
| `concurrency` | Max concurrent instances per logical agent |
| `behavior` | Optional imperative extension implementing custom reasoning or steps |
| `profiles` | Named `AgentProfile` variants |
| `inputs` / `outputs` | Typed artifacts it accepts and produces |

Composition is preferred over inheritance (Charter §6.1): an `AgentDefinition` MAY include **traits** (reusable bundles of capabilities, autonomy rules and context needs) and MAY extend at most one base definition. **[PROPOSED]**

### 4.2 AgentProfile [PROPOSED]

A named configuration of an `AgentDefinition` that changes operating parameters without changing its contract: model tier, reasoning depth, cost ceiling, latency target, tool subset. Example: `Analyst/thorough` and `Analyst/fast`. The resource manager MAY switch profiles at runtime within policy, which is how adaptive execution (Charter §14.1) changes strategy without changing the application.

**Invariant:** a profile MUST NOT add capabilities or widen autonomy beyond its definition.

### 4.3 AutonomyBoundary [PROPOSED]

The formal statement of bounded autonomy (P5). It lists what an agent may do without asking, what needs approval, and what is forbidden.

| Dimension | Examples |
|---|---|
| Work | May propose sub-work items; may split assigned work up to depth N; may not create objectives |
| Delegation | May delegate to members of the same collaboration space; may not delegate outside it |
| Spawning | May request up to N helper agents of listed definitions |
| Tools | Allowed tool capabilities; side-effect classes allowed (`read`, `write-internal`, `write-external`) |
| Spending | Per-step and per-assignment budget ceilings |
| Publishing | Artifact types it may publish; whether publication requires a gate |
| Communication | Which spaces, agents and humans it may message |
| Escalation | When it must hand control to a human |

Each rule resolves to `allow`, `require-approval` or `deny`. Anything not listed is `deny` (§11).

### 4.4 Capability [PROPOSED]

A formally described ability provided by an agent, model, tool or external service (Charter §5.1, §10.5).

| Attribute | Description |
|---|---|
| `name` | Qualified name and version, e.g. `std.text/Summarize@1` |
| `inputSchema` / `outputSchema` | Typed contract |
| `semantics` | Description and tags used for discovery |
| `sideEffects` | `none` \| `internal` \| `external`, plus reversibility |
| `qualityProfile` | Declared or measured quality characteristics |
| `costProfile` | Pricing or cost-estimation model |
| `latencyProfile` | Expected latency distribution |
| `requiredPermissions` | Permissions a consumer must hold to invoke it |

A **CapabilityProvider** is anything that implements a capability: an `Agent`, a `Model`/`ModelOffering`, a `Tool`, or an `ExternalService`. A **CapabilityRequirement** is a request for a capability with constraints (min quality, max cost, data residency, provider allow-list). The Capability Resolution Engine turns requirements into candidates; the resource manager chooses among them and records an `Allocation` (§9.4).

### 4.5 ModelBinding [PROPOSED]

How an agent obtains reasoning models. It is either:

- **Pinned** — a specific `ModelOffering` (for reproducibility or compliance), or
- **Requirement-based** — a `ModelRequirement` (capabilities such as tool-use or long context, minimum quality tier, cost and latency bounds, residency, provider allow/deny lists) resolved through ModelLattice at deployment or at runtime.

It also declares fallback and escalation rules (e.g. escalate to a higher tier after a quality-gate failure). The binding records *what is needed*; the `Allocation` records *what was chosen and why*.

### 4.6 Agent (logical entity) [PROPOSED]

| Attribute | Description |
|---|---|
| `id` | Object ID; also its principal identity |
| `definition` | Pinned `AgentDefinition` and active `AgentProfile` |
| `scope` | `execution` (default) or `persistent` (tenant/deployment-scoped, survives executions) |
| `grants` | `PermissionGrant`s held (§11) |
| `memory` | Its agent-scoped `ContextSpace`s (§7) |
| `status` | `Dormant` \| `Active` \| `Suspended` \| `Retired` |
| `history` | Assignments, evaluations received, resource consumption (feeds selection and reputation) |

**Invariants**

- An agent's effective authority is the intersection of its definition's autonomy boundary, its grants and all applicable policies.
- A persistent agent's memory MUST be isolated per tenant and MUST NOT leak between executions unless a `ContextPolicy` explicitly shares it.

---

## 5. Work Context

### 5.1 ObjectiveDefinition and Objective [PROPOSED]

An **ObjectiveDefinition** declares a desired outcome; an **Objective** is its runtime pursuit inside an execution (Charter §5.1, P3).

| Attribute | Description |
|---|---|
| `kind` | `achievement` \| `maintenance` \| `optimization` \| `reactive` |
| `outcome` | Typed description of the target result (usually one or more artifact types) |
| `successCriteria` | Machine-evaluable conditions and/or a `QualityContract` |
| `constraints` | Deadlines, budget, policies specific to this objective |
| `decomposition` | `declared` (sub-objectives/work items given), `planned` (OS planner generates), or `delegated` (an owning agent proposes), or a mix |
| `priority` | Relative priority for scheduling |
| `trigger` | For `reactive` objectives: the event pattern that activates a pursuit |
| `owner` | Optional responsible agent or human |

**Objective kinds**

| Kind | Completes when | Example |
|---|---|---|
| Achievement | Success criteria are met once | "Produce a market report" |
| Maintenance | Never completes on its own; is `Satisfied` or `Violated` over time until deactivated | "Keep the product FAQ consistent with the latest docs" |
| Optimization | A stopping rule is met (target reached, diminishing returns, budget or time exhausted) | "Minimize support response cost while CSAT ≥ 4.5" |
| Reactive | Each trigger occurrence creates a child achievement objective | "When a high-severity ticket arrives, produce a triage summary" |

**Lifecycle (achievement)**

```mermaid
stateDiagram-v2
    [*] --> Declared
    Declared --> Active : activated
    Active --> Suspended : suspend
    Suspended --> Active : resume
    Active --> Satisfied : success criteria met
    Active --> Failed : unrecoverable / deadline / budget
    Active --> Abandoned : cancelled or superseded
    Satisfied --> [*]
    Failed --> [*]
    Abandoned --> [*]
```

Maintenance objectives use `Active ⇄ Violated` instead of terminal success.

**Invariants**

- An objective MUST NOT become `Satisfied` while any mandatory quality gate bound to it is not `Passed` or `Waived` (P7).
- A sub-objective's budget and deadline MUST fit within its parent's.
- The sub-objective graph within an execution MUST be a tree.

### 5.2 WorkItem [PROPOSED]

A unit of work pursued for exactly one objective (Charter §5.1).

| Attribute | Description |
|---|---|
| `objective` | Owning objective (required) |
| `origin` | `declared` \| `planned` \| `agent-proposed` \| `remediation` |
| `requiredCapability` | What capability is needed to do it |
| `inputs` | Artifact versions or selectors it consumes |
| `expectedOutputs` | Artifact types it must produce |
| `acceptance` | Bound quality gates |
| `budget` | Sub-budget |
| `deadline`, `priority` | Scheduling inputs |
| `parent` | Optional parent work item when split |

**Lifecycle**

```mermaid
stateDiagram-v2
    [*] --> Proposed
    Proposed --> Ready : admitted and dependencies met
    Proposed --> Rejected : admission denied
    Ready --> Blocked : dependency invalidated
    Blocked --> Ready : dependency restored
    Ready --> Assigned : assignment accepted
    Assigned --> InProgress : instance started
    InProgress --> Submitted : outputs published
    InProgress --> Ready : assignment released / instance lost
    Submitted --> UnderReview : gates evaluating
    UnderReview --> Accepted : all mandatory gates pass
    UnderReview --> RevisionRequested : gate failed, remediation = revise
    RevisionRequested --> Assigned : revision assigned
    UnderReview --> Failed : remediation exhausted
    Accepted --> [*]
    Failed --> [*]
    Rejected --> [*]
    Ready --> Cancelled
    Assigned --> Cancelled
    InProgress --> Cancelled
    Cancelled --> [*]
```

Work items without bound gates go directly from `Submitted` to `Accepted`.

**Invariants**

- A work item MUST NOT enter `Ready` while any hard dependency is unmet.
- Work items MUST NOT be silently dropped: every work item ends in `Accepted`, `Failed`, `Rejected` or `Cancelled`, each with a recorded cause.

### 5.3 Assignment [PROPOSED]

The binding of a work item to a logical agent (or a human principal) with a role.

| Attribute | Description |
|---|---|
| `workItem`, `assignee` | What and who |
| `role` | `primary` \| `competitor` \| `contributor` \| `reviewer` |
| `grantedAuthority` | Execution-scoped permissions for this assignment (subset of assignee's authority) |
| `budget` | Reservation against the work item budget |
| `status` | `Offered` \| `Accepted` \| `Declined` \| `Active` \| `Released` \| `Completed` \| `Revoked` |

**Invariant:** at most one `primary` assignment is `Active` per work item. Competitive problem solving (Charter §10.1) uses multiple `competitor` assignments plus a selection rule defined on the work item.

### 5.4 Dependency [PROPOSED]

A typed directed edge between work items (or from a work item to an objective or gate).

| Type | Meaning |
|---|---|
| `completion` | B can start when A is `Accepted` |
| `artifact` | B needs an artifact version of type T produced by A |
| `gate` | B can start when gate G passes |
| `soft` | Preferred ordering; may be violated by the scheduler |

**Invariants:** hard dependencies within an execution MUST form a directed acyclic graph. If an upstream artifact is superseded, downstream items that consumed it are flagged for invalidation according to the context policy (they are not silently re-run).

---

## 6. Collaboration Context

### 6.1 CollaborationSpace [PROPOSED]

A managed environment in which entities coordinate (Charter §5.1, §10.1).

| Attribute | Description |
|---|---|
| `pattern` | `directed` \| `delegation` \| `peer` \| `collective` \| `competitive` \| `adaptive` |
| `members` | `Membership`s |
| `sharedContext` | The space's `ContextSpace` |
| `protocol` | Interaction rules: who may speak, turn-taking, quorum, decision rule, termination condition |
| `coordinator` | For `directed`: the coordinating agent or the OS |
| `objective` | The objective(s) the space serves |

**Invariants:** a space's shared context is readable only by its members (subject to context policy). Changing the pattern at runtime (adaptive collaboration) is a command subject to admission.

### 6.2 Membership [PROPOSED]

Participation of an agent or human in a space, with a role (`coordinator`, `member`, `observer`, `reviewer`, `arbiter`), join/leave times and space-scoped permissions.

### 6.3 Interaction [PROPOSED]

A recorded communication act within a space: `message`, `request`, `proposal`, `vote`, `decision`, `handoff`. Interactions are append-only and form the space's conversation history (a distinct memory kind, §7.3). An interaction MAY reference artifacts but SHOULD NOT carry large outputs itself; large outputs are artifacts.

### 6.4 Delegation [LOCKED — ADR-0005]

Transfer of responsibility for a work item (or part of it) from a delegator to a delegatee.

**Invariants (DM-06)**

- The delegatee's authority for the delegated work MUST be a subset of the delegator's authority for that work. Delegation never widens permissions.
- Delegation depth is bounded by the delegator's autonomy boundary.
- Accountability stays traceable: the delegation chain is recorded and every action under it names both the acting agent and the chain.

---

## 7. Knowledge Context

Charter §10.2 makes context a first-class OS resource and requires that persistent knowledge, working memory, conversation history and temporary execution context be modeled separately.

### 7.1 ContextSpace [PROPOSED]

A governed container of information with an owner scope: `tenant`, `application`, `execution`, `collaboration-space` or `agent`. It holds **context entries**: references to artifact versions, memory records, knowledge-source passages and interactions, each with provenance, access labels, freshness and retention.

### 7.2 ContextView, ContextPolicy, ContextResolver [PROPOSED]

- **ContextView** — a declared, permissioned projection over one or more context spaces for a consumer: which sources, which filters, freshness requirements, size/token budget, and compression strategy. Agents declare views in `contextNeeds`; they do not read spaces directly.
- **ContextPolicy** — rules for sharing, isolation, retention, redaction, compression, invalidation and cross-scope promotion (e.g. "findings accepted by gate G may be promoted from execution scope to application knowledge").
- **ContextResolver** — the service role that materializes a view into a `Context` for a specific consumer and moment, ranking by relevance within the budget.

### 7.3 Context and Memory [PROPOSED]

- **Context** — the materialized result of resolving a view for one agent instance step. It is immutable once delivered and records exactly which entries (and versions) it contained, so that any agent decision can be replayed and explained.
- **Memory** — a typed record stored in a context space. Memory kinds are distinct types, not tags:

| Kind | Scope | Lifetime | Example |
|---|---|---|---|
| `Knowledge` | Tenant / application / persistent agent | Long-lived, curated | Product facts, prior accepted findings |
| `Working` | Agent within an execution | Until the assignment ends or is checkpointed | Plans, intermediate notes |
| `Conversation` | Collaboration space or agent–human channel | Execution or retention policy | Interaction log |
| `ExecutionScratch` | Agent instance | Discarded on termination unless checkpointed | Tool-call scratch, partial drafts |

**Invariant:** memory MUST NOT move from a narrower to a wider scope (e.g. `Working` → `Knowledge`) except through a promotion rule in a context policy, which MAY require a quality gate.

### 7.4 Artifact and ArtifactVersion (DM-10) [LOCKED — ADR-0009]

An **Artifact** is a logical information product (e.g. "the market report of execution X"); an **ArtifactVersion** is one immutable revision of it.

| Attribute (version) | Description |
|---|---|
| `type` | `ArtifactType` (schema, media type, validation rules) |
| `contentRef` | Content address (hash) in object storage; small structured content MAY be inline |
| `format` | `json` when the content was checked against its declared type ([ADR-0065](decisions/0065-typed-results.md)); absent for text |
| `producer` | Agent, instance, work item and capability that produced it |
| `inputs` | Artifact versions and context used (lineage) |
| `qualityStatus` | `Unevaluated` \| `Passed` \| `Failed` \| `Waived` |
| `labels` | Access and sensitivity labels inherited from inputs unless declassified by policy |
| `supersedes` | Previous version |

**Invariants**

- An artifact version is immutable. Its content hash MUST match its content.
- Its labels MUST be at least as restrictive as the most restrictive input label, unless an authorized declassification is recorded.
- Downstream consumers that require accepted inputs MUST NOT receive a version whose `qualityStatus` is `Unevaluated` or `Failed`.

### 7.5 KnowledgeSource [PROPOSED]

An external or managed source the resolver can draw from: document stores, databases, search indexes, MCP resources, web. It declares access method, credentials scope, freshness/sync policy, labels and residency. Agents never receive the source's credentials; they receive resolved context.

---

## 8. Resources Context

### 8.1 Resource (abstract) [PROPOSED]

Anything allocatable (Charter §10.3): model offerings, agent execution capacity, tools/services, context and storage, compute/network, and human review capacity. Every resource has a `kind`, `capacity` model, `cost` model, `availability` and `permittedConsumers`.

### 8.2 Provider, Model and ModelOffering (DM-09) [LOCKED — ADR-0008]

ModelLattice is the authoritative source of model intelligence; Agent OS keeps its own domain model (Charter §11).

| Object | Owned by | Meaning in Agent OS |
|---|---|---|
| `Provider` | Agent OS (operational) | A configured connection to an inference or tool provider in an environment: endpoint, credentials scope, quotas |
| `Model` | ModelLattice (projected) | Local, cached projection of a model's identity and capabilities |
| `ModelOffering` | ModelLattice (projected) | A model as offered by a provider under specific terms (price, limits, region) |

**Rules**

- The ModelLattice adapter is an anti-corruption layer: ModelLattice types never appear in other Agent OS contexts.
- Cached projections carry `sourceVersion` and `fetchedAt`; selection decisions record the projection version used.
- Resolving a provider connection and performing inference are separate concerns (Charter §11.3): `Provider` holds the connection; an inference gateway performs calls.

### 8.3 Tool [PROPOSED]

A non-model capability provider: native function, MCP server tool, HTTP API, or enterprise service. It declares its capabilities, side-effect class, required permissions, sandbox requirements and rate limits.

### 8.4 ResourcePool [PROPOSED]

A set of interchangeable resources with shared capacity: e.g. "pooled Analyst instances", "EU GPU hosts", "legal reviewers (humans)". Pools carry capacity, queueing discipline and fairness rules across executions and tenants.

### 8.5 Budget (DM-08) [LOCKED — ADR-0007]

| Attribute | Description |
|---|---|
| `scope` | Tenant, deployment, execution, objective, work item or assignment |
| `dimensions` | Any of: money (currency), tokens, model calls, tool calls, wall time, compute time, human review minutes |
| `limits` | Per dimension: hard limit, soft threshold(s) |
| `parent` | Parent budget |
| `reserved`, `committed` | Running totals |

**Rules**

- Budgets form a tree. A child's limits MUST fit within the parent's remaining capacity at creation.
- Consumption is **reserve → commit/release**: an allocation reserves an estimate before work starts and commits actuals afterwards. This prevents concurrent work from overspending a shared budget.
- Crossing a soft threshold emits `BudgetThresholdReached` (the charter's reoptimization trigger, §8.3). Reaching a hard limit makes further reservations fail; what happens next is governed by policy (suspend, degrade, request approval, fail).

---

## 9. Optimization Context (DM-11)

### 9.1 OptimizationProfile and ObjectiveFunction [PROPOSED]

An **ObjectiveFunction** ranks the candidates that can meet the mandatory quality requirements, by cost, latency, throughput and reliability (Charter §10.3). The default order is the lowest expected cost of an accepted outcome, then latency, then reliability; weights or a deadline-first order may be declared instead. Quality is never a weighted term, so a cheaper candidate cannot make up for missing mandatory quality ([ADR-0027](decisions/0027-optimize-expected-cost-of-accepted-outcome.md)). It acts as a constraint, or as cost through the chance of failure and repair. An **OptimizationProfile** bundles an objective function with constraints and SLOs and is attached to an application, objective or work item.

### 9.2 Constraint [PROPOSED]

A condition on allocations: `hard` (MUST hold; violations make a plan infeasible) or `soft` (penalized in the objective function). Examples: "data stays in EU" (hard), "prefer providers with existing contracts" (soft).

### 9.3 SLO [PROPOSED]

A target on a measured indicator over a window ("p95 work-item latency < 10 min over 24 h"). SLO breaches emit events that MAY trigger replanning.

### 9.4 Allocation (dominance rule: [LOCKED — ADR-0006])

The record of a resource decision: requirement, candidates considered, chosen provider/offering/agent/profile, expected cost/quality/latency, constraints evaluated, and rationale. Allocations are immutable records; reallocation creates a new allocation referencing the previous one.

**Dominance rule:** an allocation MUST NOT violate a hard constraint, and MUST NOT be chosen if it makes a mandatory quality gate infeasible, regardless of objective-function score. Cost minimization never overrides mandatory quality (Charter §10.3).

---

## 10. Quality Context (DM-07)

### 10.1 QualityContract [PROPOSED]

A reusable, versioned definition of acceptance (Charter §5.1, §10.4).

| Attribute | Description |
|---|---|
| `subject` | What it applies to: artifact type, work item, objective, execution |
| `criteria` | List of criteria, each: description, `Evaluator` reference, threshold, `mandatory` or `advisory`, weight |
| `aggregation` | How criteria combine into a verdict (all-mandatory-pass, weighted score ≥ x, …) |
| `evidenceRequirements` | What evidence must be retained |

### 10.2 Evaluator [PROPOSED]

An implementation of a criterion check.

| Kind | Example |
|---|---|
| `deterministic` | Schema validation, citation-link check, unit tests, regex rules |
| `model` | LLM-as-judge with a rubric, factuality checker |
| `human` | Reviewer task routed to a human pool |
| `composite` | Ordered or voting combination of evaluators |

Deterministic evaluators SHOULD be preferred where they can decide the criterion (Charter §10.4).

### 10.3 QualityGate and Evaluation [LOCKED — ADR-0006]

A **QualityGate** binds a contract to a lifecycle transition point: artifact publication, work item `Submitted → Accepted`, objective `Active → Satisfied`, execution completion, or memory promotion. An **Evaluation** is one run of a gate against a subject, producing a **verdict** (`Passed`, `Failed`, `Inconclusive`, `Waived`) and **Evidence**.

**Invariants**

- A transition guarded by a mandatory gate MUST NOT occur until the gate's latest evaluation for that subject is `Passed` or `Waived`.
- **Independence:** for a mandatory gate, the evaluator MUST NOT be the producing agent, and model-based evaluators SHOULD NOT share the producing agent's context. The required degree of independence (different model family, different provider, human) is configurable per contract.
- A `Waived` verdict requires an `Approval` from a principal authorized to waive that gate.
- `Inconclusive` is never treated as `Passed`.

### 10.4 Evidence [PROPOSED]

Immutable records supporting a verdict: evaluator outputs, scores, rationales, test logs, reviewer notes, the exact artifact versions and context evaluated. Evidence is retained per the contract's requirements and is linked from the audit trail.

### 10.5 RemediationPolicy [PROPOSED]

What happens after a failed or inconclusive evaluation, as an ordered list of steps with limits: `revise` (send back to producer with feedback), `retry` (same producer, fresh attempt), `escalate-model` (switch profile/model tier), `reassign` (different agent), `request-human-review`, `waive-with-approval`, `fail`. Each step consumes budget and is bounded by an attempt limit.

---

## 11. Governance Context (DM-06)

### 11.1 Principal [PROPOSED]

Any identity that can act: `HumanPrincipal`, `ServicePrincipal` (applications/integrations), `AgentPrincipal` (a logical `Agent`). Agent instances act as their agent's principal plus an instance-bound session.

### 11.2 Policy [PROPOSED]

A versioned rule set evaluated during admission and at gate/allocation points. Policy kinds: `access`, `autonomy`, `resource`, `context`, `data` (residency, retention, redaction), `approval`, `quality`. Policies are attached at tenant, environment, application, deployment, execution, space or agent scope.

### 11.3 PermissionGrant [LOCKED — ADR-0005]

`(principal, action, resource pattern, conditions, scope, expiry, grantor)`.

**Rules**

- **Default deny.** No permission exists unless granted.
- Agents MUST NOT inherit the application's or the invoking user's permissions automatically (Charter §13). They receive explicit grants, typically scoped to an execution or assignment.
- A grantor can only grant authority it holds and is permitted to delegate.
- Secrets are never granted to agents as values; agents are granted the right to invoke a capability that uses the secret.

### 11.4 Approval [PROPOSED]

A request for a human (or authorized service) decision, raised by admission (`require-approval` rules), gate waivers, budget overruns or escalation. It records the request, the context shown to the approver, the decision, the decider and time. Pending approvals suspend only the dependent work, not the whole execution, unless policy says otherwise.

### 11.5 Policy combination [PROPOSED]

When several policies apply, `deny` overrides `require-approval`, which overrides `allow`. Narrower scopes may restrict but never relax broader-scope policies, except where the broader policy explicitly delegates that decision.

### 11.6 AuditRecord [PROPOSED]

Append-only record of every admitted and rejected command, approval, grant change, policy change, allocation and gate verdict, with principal, delegation chain, cause (correlation/causation IDs) and timestamp. Audit records are not mutable by any principal, including tenant administrators, and the audit log cannot be disabled by the agents it records.

---

## 12. Runtime Context

### 12.1 Execution [PROPOSED]

One run of a deployed application (Charter §7.1).

| Attribute | Description |
|---|---|
| `deployment` | Owning deployment (and therefore pinned application version) |
| `inputs` | Typed inputs |
| `initiator` | Principal that started it |
| `rootObjectives` | Objectives activated at start |
| `budget` | Root execution budget |
| `sequence` | Current position in its ordered event stream |
| `status` | See lifecycle |

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> Active : start
    Active --> Suspended : suspend / awaiting approval (policy)
    Suspended --> Active : resume
    Active --> Recovering : host failure detected
    Recovering --> Active : restored from checkpoint + events
    Active --> Completing : root objectives terminal
    Completing --> Completed : final gates passed, outputs published
    Completing --> Failed : final gates failed
    Active --> Failed : unrecoverable error / hard budget exhausted (policy)
    Active --> Cancelled : cancel
    Suspended --> Cancelled : cancel
    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
```

**Invariants**

- An execution MUST be reconstructible from its latest checkpoint plus subsequent events (P9).
- Cancellation MUST propagate to all owned agent instances and release all reservations.

### 12.2 AgentInstance [PROPOSED]

One activation of a logical agent (Charter §7.1 agent lifecycle).

| State | Meaning |
|---|---|
| `Instantiating` | Host, sandbox and grants being prepared |
| `Active` | Ready; context resolved |
| `Running` | Executing a step |
| `Waiting` | Blocked on a tool, message, approval or dependency |
| `Suspended` | Checkpointed and released from host |
| `Terminated` | Ended, with reason `completed` \| `failed` \| `cancelled` \| `evicted` |

`Suspended → Active` is resumption, possibly on a different host. The instance holds no authority of its own; revoking the agent's grants takes effect on its instances immediately.

### 12.3 Event [LOCKED concept, PROPOSED envelope]

Something that happened. Immutable.

| Envelope field | Description |
|---|---|
| `id` | Unique event ID |
| `type`, `typeVersion` | e.g. `WorkItem.Accepted` v1 |
| `subject` | Object the event is about |
| `execution`, `sequence` | Execution stream and position (runtime events) |
| `tenant` | Tenant |
| `occurredAt` | Time |
| `actor` | Principal and delegation chain |
| `correlationId` | Groups everything caused by one root request |
| `causationId` | The command or event that directly caused this one |
| `payload` | Typed body |

### 12.4 Command [LOCKED concept, PROPOSED envelope]

A request to perform an operation; may be rejected.

| Envelope field | Description |
|---|---|
| `id`, `idempotencyKey` | Duplicate commands with the same key have no additional effect |
| `type` | e.g. `AssignWork`, `RequestRevision`, `PublishArtifact` |
| `target` | Target object and expected revision (optional) |
| `issuer`, `origin` | Principal and origin (`application` \| `agent` \| `human` \| `system`) |
| `correlationId`, `causationId` | Causality |
| `payload` | Typed body |

### 12.5 State and Checkpoint [PROPOSED]

- **State** is the materialized, authoritative current condition of runtime objects, derived from the event stream and kept transactionally consistent per execution. Whether a given domain is fully event-sourced or state-stored with an event log is an implementation choice (Charter §8.4); the domain contract is only that state and events never disagree.
- A **Checkpoint** captures an execution's state at a sequence number plus references to agent working memory needed to resume instances. Recovery = latest checkpoint + replay of later events.

---

## 13. Canonical Commands and Events (initial catalog) [PROPOSED]

Names follow `Noun.PastTense` for events and `VerbNoun` for commands.

| Area | Commands | Events |
|---|---|---|
| Application | `ValidateApplicationVersion`, `PublishApplicationVersion`, `Deploy`, `DrainDeployment` | `ApplicationVersion.Published`, `Deployment.Activated`, `Deployment.Failed` |
| Execution | `StartExecution`, `SuspendExecution`, `ResumeExecution`, `CancelExecution` | `Execution.Started`, `Execution.Suspended`, `Execution.Recovering`, `Execution.Completed`, `Execution.Failed` |
| Objective | `ActivateObjective`, `DecomposeObjective`, `AbandonObjective` | `Objective.Activated`, `Objective.Decomposed`, `Objective.Satisfied`, `Objective.Violated`, `Objective.Failed` |
| Work | `ProposeWorkItem`, `AssignWork`, `ReleaseAssignment`, `SubmitWork`, `RequestRevision`, `CancelWorkItem` | `WorkItem.Proposed`, `WorkItem.Ready`, `WorkAssigned`, `WorkItem.Submitted`, `WorkItem.Accepted`, `WorkItem.RevisionRequested`, `WorkItem.Failed` |
| Agents | `InstantiateAgent`, `SuspendAgentInstance`, `TerminateAgentInstance`, `SwitchAgentProfile` | `AgentInstance.Started`, `AgentInstance.Suspended`, `AgentInstance.Terminated`, `Agent.ProfileSwitched` |
| Collaboration | `CreateSpace`, `AddMember`, `PostInteraction`, `Delegate`, `AcceptDelegation` | `Space.Created`, `Member.Joined`, `Interaction.Posted`, `Delegation.Proposed`, `Delegation.Accepted` (ADR-0051: two commands, a proposal and its acceptance) |
| Knowledge | `PublishArtifact`, `PromoteMemory`, `InvalidateContext` | `Artifact.Published`, `Memory.Promoted`, `Context.Invalidated` |
| Resources | `ReserveBudget`, `CommitUsage`, `Allocate` | `Budget.Reserved`, `BudgetThresholdReached`, `Budget.Exhausted`, `Allocation.Made` |
| Quality | `EvaluateGate`, `WaiveGate` | `QualityGate.Passed`, `QualityGate.Failed`, `QualityGate.Waived`, `Evaluation.Inconclusive` |
| Governance | `RequestApproval`, `Decide`, `Grant`, `Revoke` | `Approval.Requested`, `Approval.Granted`, `Approval.Denied`, `Permission.Granted`, `Permission.Revoked`, `CommandRejected` |

---

## 14. Worked Example — MVP "Market Brief" Application

This example exercises every item of the MVP scope (Charter §15.1) against the model. Names are illustrative.

**Definitions (ApplicationVersion `acme.research/MarketBrief@0.1.0`)**

| Object | Content |
|---|---|
| Input | `topic: Text`, `deadline: Duration` |
| `ObjectiveDefinition` `ProduceBrief` | kind `achievement`; outcome `MarketBrief` artifact; decomposition `declared` |
| `AgentDefinition` `Researcher` | provides `research/GatherFindings`; requires `web/Search` tool and a model with tool-use; autonomy: may split own work to depth 1, tools `read` only, per-assignment spend ≤ $2 |
| `AgentDefinition` `Writer` | provides `writing/ComposeBrief`; requires long-context model; may request revision input from `Researcher` via the space |
| `ArtifactType`s | `ResearchFindings` (claims with source URLs), `MarketBrief` (sections + citations) |
| `QualityContract` `BriefAcceptance` | mandatory: every claim cites a finding (deterministic); mandatory: factual consistency with findings ≥ 0.8 (model evaluator, different model family from Writer); advisory: readability |
| `QualityGateDefinition` | on `MarketBrief` work item `Submitted → Accepted`; remediation: revise ×2, escalate-model ×1, fail |
| Budget template | execution: $10, 30 min wall time; soft threshold at 80% |
| `CollaborationSpaceDefinition` | pattern `directed`, coordinator = OS, members Researcher + Writer |

**Runtime trace (abridged)**

1. `StartExecution` (human via SDK) → `Execution.Started`, root budget created, `Objective.Activated(ProduceBrief)`.
2. Declared decomposition → `WorkItem.Proposed(Gather)`, `WorkItem.Proposed(Compose, depends on Gather: artifact ResearchFindings)`.
3. Resolver resolves `Researcher` model requirement via ModelLattice → `Allocation.Made`; `AssignWork` → `WorkAssigned`; `AgentInstance.Started`.
4. Researcher issues `PublishArtifact(ResearchFindings v1)` → admitted → `Artifact.Published` → Compose becomes `Ready` (reaction from Charter §8.3: `make Writer.eligible`).
5. Writer submits `MarketBrief v1` → gate evaluates → citation check passes, consistency 0.71 → `QualityGate.Failed` → remediation `revise` → `RequestRevision` → Writer produces v2 → `QualityGate.Passed` → `WorkItem.Accepted`.
6. Spend reaches 80% → `BudgetThresholdReached` → optimizer switches Writer to a cheaper profile for any remaining steps (`Agent.ProfileSwitched`), within the dominance rule.
7. Host crash during step 5 → `Execution.Recovering` → restored from checkpoint + event replay; Writer instance resumes on a new host with the same logical identity.
8. `Objective.Satisfied` → `Execution.Completed`; output `MarketBrief v2` returned; full trace observable through events, allocations, evaluations and audit records.

**MVP coverage**

| MVP item (Charter §15.1) | Exercised by |
|---|---|
| 1 Declarative definition | ApplicationVersion |
| 2 Typed agents | AgentDefinitions with capability contracts |
| 3 Objective & work management | Objective + 2 work items + dependency |
| 4 Two collaborating agents | Researcher, Writer in a directed space |
| 5 Artifact exchange | ResearchFindings, MarketBrief versions |
| 6 Event-driven transitions | Steps 2–8 |
| 7 ModelLattice integration | Step 3 allocation |
| 8 Budget management | Step 6 |
| 9 Independent quality gate | Step 5, different model family |
| 10 Durable state & recovery | Step 7 |
| 11 External invocation | Step 1 via SDK |
| 12 Observability | Event stream, allocations, evidence, audit |

### 14.1 Suggested MVP subset of the model

To keep the first runtime small, the MVP SHOULD implement: execution-scoped agents only (no persistent agents), `ephemeral` execution model only, `achievement` objectives only, `declared` decomposition plus agent-proposed splits, `directed` collaboration only, `Working` and `Conversation` memory only, single-currency money + token budgets, deterministic and model evaluators (no human evaluator), and `allow`/`deny` autonomy rules (approvals deferred). Everything omitted remains in the model so the MVP does not paint the architecture into a corner.

---

## 15. Open Questions

These are intentionally left open and assigned to the document that should resolve them.

| # | Question | Resolve in |
|---|---|---|
| Q1 | Is there an organizational scope (workspace/project/team) between Tenant and AgentApplication? | Domain Model v0.2 |
| Q2 | How are running executions migrated to a new application version, if at all? | Runtime Architecture — proposed in [03-runtime.md §10.6](03-runtime.md) |
| Q3 | How does the planner decompose objectives, and how are agent-proposed decompositions scored and admitted? | Objective & Collaboration Engine design |
| Q4 | Negotiation and conflict-resolution protocols inside peer/collective spaces | Collaboration design |
| Q5 | Consistency model for context shared across concurrent agents (snapshot vs. live views) | Context OS Architecture — proposed in [04-context-os.md §6.1](04-context-os.md) |
| Q6 | Relevance ranking, compression and invalidation algorithms | Context OS Architecture — contracts proposed in [04-context-os.md §3.4, §3.6, §6.3](04-context-os.md); algorithms still open |
| Q7 | Optimization algorithms and how estimates are learned from history | Resource & Quality Architecture — model proposed in [05-resource-quality.md §4–§5](05-resource-quality.md); algorithms still open |
| Q8 | Calibration and trust of model-based evaluators; required independence levels | Resource & Quality Architecture — proposed in [05-resource-quality.md §8.3, §9](05-resource-quality.md) |
| Q9 | Ordering, delivery and replay guarantees across executions; event schema evolution | Runtime / Event Fabric design — proposed in [03-runtime.md §5.3–5.4](03-runtime.md) |
| Q10 | Package format, dependency resolution, signing | Application Packaging design |
| Q11 | Cross-installation identity, trust and delegated execution | Federation design |
| Q12 | How AOL surfaces each concept (keywords vs. library types); which concepts are user-definable types | AOL Language Architecture — proposed in [02-aol-language.md §4.1](02-aol-language.md) |
| Q13 | Agent reputation/history: what is recorded and how it affects selection without creating unfair feedback loops | Resource & Quality Architecture — proposed in [05-resource-quality.md §4.4](05-resource-quality.md) |
| Q14 | Whether humans are modeled as `Agent`s with a human backing, or only as principals with assignments | Domain Model v0.2 |

---

## 16. Traceability to the Charter

| Charter requirement | Where addressed |
|---|---|
| P1 Declarative by default | §1.3 Definition layer, §3.2 |
| P2 Object-oriented composition | §2, §4.1 traits/composition |
| P3 Objective-oriented execution | §5 |
| P4 Event-driven | §2.7, §12.3–12.4, §13 |
| P5 Bounded autonomy | §2.7 admission, §4.3 |
| P6 Intelligent resource management | §8, §9 |
| P7 Quality as invariant | §5.1 invariant, §10.3 |
| P8 Adaptive but governed | §4.2 profiles, §9.4 dominance, §2.7 |
| P9 Distributed and recoverable | §2.6, §12.1, §12.5 |
| P10 Extensibility and independence | §4.4 capability providers, §8.2 anti-corruption layer |
| §7.1 Agent vs instance identity | §2.2 (DM-01) |
| §8.1 Events ≠ commands | §12.3–12.4 |
| §8.4 Not mandatory pure event sourcing | §12.5 |
| §10.2 Separate memory kinds | §7.3 |
| §10.3 Cost never overrides mandatory quality | §9.4 (DM-11) |
| §11 ModelLattice independence | §8.2 (DM-09) |
| §13 No automatic permission inheritance | §11.3 |
