# Agent OS — Architecture & Vision Charter

| Field | Value |
|---|---|
| Version | 1.0 |
| Date | 28 November 2026 |
| Status | Foundational Architecture Direction |
| Document Type | Product Vision, Conceptual Architecture & Strategic Roadmap |

> **Agent OS** — A declarative, event-driven, objective-oriented operating environment for developing, executing, coordinating and governing intelligent applications.

This document is the foundational reference for future architecture discussions and will eventually guide the engineering team. It distinguishes between decisions that are **locked**, architectural directions that are **endorsed**, and concepts that still **require detailed design**. This matters because we are defining a new computing abstraction, and an early brainstorming idea must not accidentally become an irreversible implementation constraint.

---

## 1. Executive Summary

Agent OS is envisioned as a programmable operating environment for developing and operating intelligent applications composed of autonomous and semi-autonomous agents.

It aims to address the fundamental challenges of modern agent-based systems:

- Intelligent agent orchestration and coordination.
- Dynamic task decomposition and work allocation.
- Context construction, sharing, isolation and lifecycle management.
- Model and tool selection.
- Economic optimization, including cost, performance and latency.
- Quality assurance, verification and outcome governance.
- Long-running execution, state management and recovery.
- Distributed execution across heterogeneous infrastructure.

Rather than requiring developers to implement these mechanisms independently, Agent OS will provide them as native operating-system capabilities.

Applications will declare their objectives, intelligent entities, capabilities, constraints, collaboration requirements and quality expectations. Agent OS will determine and manage how those requirements are fulfilled.

The platform will use a hybrid programming model combining declarative, object-oriented application definitions with imperative extensions for specialized behavior.

> **North Star:** Make intelligent application development as structured, programmable, composable and manageable as conventional software development, while enabling the autonomous and adaptive characteristics of AI agents.

---

## 2. Product Vision and Positioning

### 2.1 Product Definition

Agent OS is a declarative, event-driven and objective-oriented operating environment that manages intelligent entities, their collaboration, knowledge, resources and outcomes.

It is **not** simply:

- An LLM wrapper.
- A multi-agent framework.
- A workflow engine.
- A prompt orchestration tool.
- A model-selection platform.

It is a higher-level computing abstraction that combines the capabilities of these systems into a coherent operating environment.

### 2.2 Fundamental Principles

| ID | Principle | Statement |
|---|---|---|
| P1 | Declarative by Default | Developers describe what an application must accomplish, its requirements and its constraints rather than explicitly programming every execution step. |
| P2 | Object-Oriented Composition | Applications are composed of typed, reusable entities with explicit identities, responsibilities, contracts and relationships. |
| P3 | Objective-Oriented Execution | Objectives represent the desired outcomes. Tasks, agents, resources and collaboration structures are managed in pursuit of those objectives. |
| P4 | Event-Driven Architecture | Applications and operating-system services communicate through events, state transitions and authorized commands. |
| P5 | Bounded Agent Autonomy | Agents may reason, collaborate, propose work and make decisions within their assigned autonomy boundaries. Agent OS retains authority over execution governance. |
| P6 | Intelligent Resource Management | Models, agents, tools, context, computation, time and money are managed as resources. |
| P7 | Quality as an Execution Invariant | Quality is not merely evaluated after execution. Quality requirements influence planning, collaboration, progression and completion. |
| P8 | Adaptive but Governed | The operating system may dynamically modify execution strategies while respecting application objectives, constraints, policies and quality requirements. |
| P9 | Distributed and Recoverable | Applications must support asynchronous, long-running and distributed execution with durable state and recovery. |
| P10 | Extensibility and Independence | The architecture must support heterogeneous agents, models, tools, providers and execution environments without imposing unnecessary vendor or implementation dependencies. |

---

## 3. Foundational Architecture Decisions

The following decisions are established as the current architectural direction.

| Area | Locked direction |
|---|---|
| Product identity | Agent Operating System |
| Primary abstraction | Intelligent application operating environment |
| Application model | Objective-oriented |
| Programming model | Hybrid declarative and imperative |
| Language direction | Strongly typed, object-oriented declarative language |
| Runtime model | Logical kernel with dedicated execution environments |
| Application architecture | Event-driven by default |
| Agent autonomy | Bounded autonomy under OS governance |
| Coordination | Hybrid centralized and federated |
| State management | Authoritative state with durable event history |
| Context management | Native OS-managed subsystem |
| Resource management | Unified intelligent resource management |
| Quality management | Native quality contracts and quality gates |
| Model intelligence | Integrated with ModelLattice |
| External integrations | APIs, MCP and SDKs |
| Deployment | Managed SaaS, self-hosted and distributed |
| Developer experience | Language, SDKs, CLI and visual Studio |

These decisions establish architectural direction. They do not imply that every implementation detail or protocol has already been finalized.

---

## 4. Conceptual Architecture

The platform is organized into six major architectural planes.

### 4.1 Intent and Application Plane

Defines **what** an application should accomplish.

- Application definitions.
- Objectives and expected outcomes.
- Agent declarations.
- Collaboration requirements.
- Resource constraints.
- Quality contracts.
- Application policies.
- Deployment specifications.

### 4.2 Intelligence and Planning Plane

Determines **how** declared objectives can be accomplished.

- Objective decomposition.
- Work generation.
- Capability discovery.
- Agent selection.
- Planning and replanning.
- Delegation.
- Collaboration planning.
- Decision support.

### 4.3 Context and Knowledge Plane

Manages information required by intelligent entities.

- Context construction.
- Memory management.
- Knowledge discovery.
- Artifact management.
- Context sharing.
- Relevance evaluation.
- Context compression.
- Provenance and permissions.
- Context lifecycle and invalidation.

### 4.4 Resource and Optimization Plane

Manages the economic and operational efficiency of execution.

- Model selection.
- Agent allocation.
- Tool allocation.
- Budget management.
- Cost optimization.
- Latency optimization.
- Throughput management.
- Resource scheduling.
- Adaptive resource allocation.

### 4.5 Quality and Governance Plane

Ensures that execution remains controlled and outcomes satisfy application requirements.

- Quality contracts.
- Independent verification.
- Evaluation.
- Quality gates.
- Evidence management.
- Permission enforcement.
- Human approval.
- Auditability.
- Remediation policies.

### 4.6 Execution and Runtime Plane

Provides the actual execution infrastructure.

- Agent lifecycle.
- Agent execution environments.
- Scheduling.
- State management.
- Event processing.
- Artifact exchange.
- Checkpointing.
- Fault recovery.
- Distributed execution.

---

## 5. Core Object Model

The object model will be a foundational part of Agent OS. The following object families are proposed.

| Object family | Core objects |
|---|---|
| Application | AgentApplication, Environment, Deployment |
| Intelligence | Agent, AgentProfile, Capability, ModelBinding |
| Work | Objective, WorkItem, Assignment, Dependency |
| Collaboration | CollaborationSpace, Membership, Interaction, Delegation |
| Knowledge | Context, Memory, Artifact, KnowledgeSource |
| Resources | Model, Tool, Provider, Budget, ResourcePool |
| Optimization | ObjectiveFunction, Constraint, SLO, Allocation |
| Quality | QualityContract, Evaluator, QualityGate, Evidence |
| Governance | Policy, Permission, Approval, AuditRecord |
| Runtime | Execution, AgentInstance, Event, State, Checkpoint |

### 5.1 Fundamental Domain Concepts

- **AgentApplication** — The deployable unit containing objectives, agent definitions, collaboration structures, policies, resource requirements and quality contracts.
- **Objective** — A desired outcome that the operating system must achieve or maintain. Objectives may be achievement, maintenance, optimization or reactive objectives.
- **WorkItem** — A manageable unit of work generated or declared in pursuit of an objective.
- **Agent** — An intelligent entity with identity, capabilities, responsibilities, autonomy boundaries, context requirements and lifecycle.
- **Capability** — A formally described ability that an agent, model, tool or external service can provide.
- **CollaborationSpace** — A managed environment in which multiple intelligent entities coordinate, communicate, delegate and exchange information.
- **Context** — A managed information environment providing relevant information to an agent or execution.
- **Artifact** — A structured, versioned and traceable information product exchanged between agents and application components.
- **Resource** — A managed execution resource, including models, tools, agents, computation, storage and other external services.
- **QualityContract** — A formal definition of expected outcome quality and acceptance requirements.

These concepts will be refined into formal types, interfaces, relationships and lifecycle specifications (see [01-domain-model.md](01-domain-model.md)).

---

## 6. Agent Programming Language

### 6.1 Language Vision

Agent OS will investigate a dedicated programming language provisionally named **AOL (Agent Operating Language)**. AOL should provide a high-level abstraction for defining intelligent applications.

It should support:

- Strong typing.
- Object definitions.
- Interfaces and contracts.
- Composition and reusable definitions.
- Declarative expressions.
- Constraints and policies.
- Reactive event declarations.
- Runtime bindings.
- Imperative extensions.
- Versioning and extensibility.

The language should prioritize composition and explicit contracts rather than relying on deep inheritance hierarchies.

### 6.2 Hybrid Programming Model

| Concern | Programming approach |
|---|---|
| Application definition | Declarative |
| Agent definition | Declarative + imperative |
| Collaboration | Declarative |
| Context management | Declarative policies |
| Resource allocation | Declarative objectives and constraints |
| Quality evaluation | Declarative contracts + executable evaluators |
| Specialized business logic | SDK and imperative code |
| External integration | APIs, SDKs and MCP |
| Runtime execution | Agent OS |

### 6.3 Visual and Code-First Development

The same application model should be accessible through:

1. Code-first language development.
2. Visual declarative application design.
3. Programmatic specification management.

All three must operate on the same **canonical specification representation**.

YAML and JSON may be supported as serialization formats, but they should not define the ultimate programming abstraction.

---

## 7. Agent Application Model

An Agent Application is the primary unit of development, packaging, deployment, versioning and management. It consists of:

- Application metadata.
- Objectives.
- Agent definitions.
- Collaboration definitions.
- Context definitions.
- Quality contracts.
- Resource policies.
- Security and governance policies.
- Application dependencies.
- Custom behavior implementations.

### 7.1 Lifecycle Separation

Three distinct lifecycles must be maintained.

| Lifecycle | Stages |
|---|---|
| Application | Development, validation, packaging, publishing, deployment, versioning |
| Execution | Creation, activation, suspension, resumption, completion, cancellation, recovery |
| Agent | Instantiation, activation, execution, suspension, resumption, termination |

A deployed application may have many concurrent execution instances. Each execution may create multiple agent instances dynamically.

**Agent identity must remain distinct from agent instance identity.**

### 7.2 Application Packaging

A standardized application package format is proposed, provisionally **`.aopkg`**. Packages should contain:

- Application specifications.
- Agent definitions.
- Collaboration definitions.
- Context and quality policies.
- Dependencies.
- Custom executable extensions.
- Deployment metadata.

The package format should support versioning, reproducibility, dependency resolution and portability.

---

## 8. Event-Driven Architecture

Agent Applications will be event-driven by default. However, Agent OS will combine event-driven execution with authoritative state, declarative policies, commands and objective-driven planning.

### 8.1 Fundamental Concepts

| Concept | Meaning |
|---|---|
| Event | Something that happened |
| Command | A request to perform an operation |
| State | Current authoritative condition |
| Policy | Rules governing behavior |
| Objective | Desired outcome |

Events and commands must remain distinct. For example:

- `ArtifactPublished` is an event.
- `AssignWork` is a command.
- `WorkAssigned` is an event.
- `QualityGateFailed` is an event.
- `RequestRevision` is a command.

### 8.2 Event Fabric

Agent OS will investigate a native **Event Fabric** supporting:

- Durable event publication.
- Event subscriptions.
- Event routing and filtering.
- Event correlation.
- Event replay.
- Event versioning.
- Reliable delivery.
- State transition processing.

### 8.3 Reactive Execution

The language should support declarative event subscriptions and reactive policies. Example conceptual syntax:

```aol
on Artifact.Published
where artifact.type == ResearchFindings {
    make Analyst.eligible
}

on QualityGate.Failed {
    request revision from Analyst
}

on Resource.BudgetThresholdReached {
    initiate Reoptimization
}
```

### 8.4 State and Event Persistence

The proposed persistence model combines:

- Durable event history.
- Materialized execution state.
- Versioned artifacts.
- Durable commands and execution records.
- Checkpoints.
- Recoverable state transitions.

Pure event sourcing for every data domain is **not** a mandatory architectural decision.

Reliability requirements include idempotent processing, duplicate handling, concurrency control and recovery.

---

## 9. Agent Runtime Architecture

The runtime will provide an **Agent Execution Environment (AEE)**: a managed environment in which an agent instance operates through controlled operating-system interfaces.

AEE interfaces should include:

- Reasoning Interface.
- Context Interface.
- Memory Interface.
- Tool Interface.
- Collaboration Interface.
- Artifact Interface.
- Resource Interface.
- Governance Interface.

The runtime kernel manages identity, lifecycle, execution state, scheduling, resource enforcement, checkpoints, cancellation and recovery.

### 9.1 Execution Models

The platform should investigate support for ephemeral, persistent, pooled, actor-like, distributed and embedded agents.

An agent should not require a permanently running process. A durable logical agent identity may have execution instances created only when required.

### 9.2 Runtime Components

- Application Host
- Specification Compiler
- Planner
- Scheduler
- Agent Host
- Coordination Broker
- Context Service
- Artifact Service
- Resource Manager
- Quality Engine
- State and Event Engine
- Recovery Manager

---

## 10. Native Operating-System Subsystems

### 10.1 Coordination and Collaboration Engine

Manages agent participation and collaboration. Supported collaboration patterns should include directed coordination, delegation, peer collaboration, collective collaboration, competitive problem solving and adaptive collaboration.

The OS controls application-level state, permissions, scheduling and resource allocation. Agents retain bounded autonomy within these constraints.

### 10.2 Context OS

Context must be a first-class operating-system resource. Proposed concepts: **Context Space**, **Context View**, **Context Artifact**, **Context Policy**, **Context Resolver**.

The Context OS will manage relevance, construction, permissions, sharing, compression, freshness, provenance, synchronization and lifecycle.

Persistent knowledge, working memory, conversation history and temporary execution context must be modeled separately.

### 10.3 Resource and Economic Management

The Resource Manager will treat the following as allocatable resources: AI models and offerings, agent execution capacity, tools and external services, context and storage, compute and network resources, and human review capacity.

The optimization engine should consider outcome quality, cost, latency, throughput and reliability.

**Cost minimization must not compromise mandatory quality requirements.**

### 10.4 Quality Assurance and Governance

Quality will be managed through reusable contracts and evaluation mechanisms. Core components: Quality Contract, Evaluator, Quality Gate, Verifier, Evidence Manager, Remediation Policy.

Deterministic checks should be preferred where appropriate, supplemented by model-based evaluation where needed.

Mandatory quality gates can prevent invalid artifacts or incomplete work from progressing.

### 10.5 Capability and Tool Infrastructure

Agent OS will maintain a federated capability-resolution architecture. Potential capability sources: Native Agent Registry, External Agent Registries, ModelLattice, MCP Servers, Tool Registries, Enterprise Capability Registries.

The **Capability Resolution Engine** should provide a unified interface for discovering and resolving capabilities.

---

## 11. ModelLattice Integration

ModelLattice is an independent AI Model Intelligence Infrastructure platform and a strategic dependency of Agent OS. **The two products must retain independent domain models and service contracts.**

### 11.1 ModelLattice Responsibilities

Model discovery, capability intelligence, model and offering comparison, provider connection information, performance intelligence, cost intelligence, model relationships, provider abstraction.

### 11.2 Agent OS Responsibilities

Determine application-level model requirements, resolve suitable models and offerings, select models at design time or runtime, optimize model allocation, handle fallback and escalation, maintain execution records.

### 11.3 Integration Mechanisms

Agent OS will consume ModelLattice through REST APIs and MCP.

A dedicated integration adapter will isolate ModelLattice-specific contracts from the internal orchestration domain.

The system should support local caching of selected metadata without replacing ModelLattice as the authoritative intelligence source.

Provider connection resolution and actual inference execution must remain separate concerns. Inference execution will be handled through appropriate provider adapters or gateways.

---

## 12. Application Consumption and Product Ecosystem

### 12.1 Developer Experiences

Agent Studio, Visual Declarative Designer, Code-First IDE Support, CLI, Developer Portal, Application Registry, Package Registry.

### 12.2 SDKs

Proposed logical .NET package family:

```
AgentOS.Abstractions
AgentOS.Language
AgentOS.Compiler
AgentOS.Application
AgentOS.Client
AgentOS.Runtime
AgentOS.Agent
AgentOS.Context
AgentOS.Collaboration
AgentOS.Quality
AgentOS.Resources
AgentOS.Extensions.MCP
```

Future language ecosystems should include TypeScript, Python and Java.

The SDK architecture should distinguish authoring, application consumption and runtime extension development.

### 12.3 Consumption Patterns

1. Embedded SDK consumption.
2. REST and event API consumption.
3. CLI and CI/CD deployment.
4. Managed SaaS.
5. Self-hosted deployments.
6. Distributed and hybrid deployments.
7. Visual application development.

### 12.4 Deployment Models

Managed SaaS, customer-managed cloud, private cloud, on-premises, hybrid distributed execution, selected embedded runtime deployments.

Control plane and execution plane should be independently deployable.

---

## 13. Security, Governance and Operational Requirements

The architecture must incorporate: multi-tenancy, agent identity, role and capability-based permissions, secrets management, agent sandboxing, network and tool access restrictions, application isolation, audit trails, execution observability, version management, human approvals, distributed federation.

**Agents must not automatically inherit all application permissions.** Access should be explicitly granted according to identity, role, context, resource and policy.

---

## 14. Future Architectural Goals

1. **Adaptive Intelligent Applications** — change execution strategy in response to new information, quality failures, resource constraints, latency changes, agent availability and environmental changes.
2. **Dynamic Agent Populations** — instantiate, suspend, reuse and terminate agents according to workload.
3. **Distributed Agent Collaboration** — coordinate across organizational and infrastructure boundaries.
4. **Intelligent Economic Optimization** — optimize the total cost of achieving an outcome, not merely individual model calls.
5. **Continuous Quality Governance** — quality contracts influence execution from planning through final acceptance.
6. **Reusable Intelligent Components** — publish and consume agents, capabilities, collaboration patterns, evaluators and components.
7. **Simulation and Optimization Laboratory** — application simulation, agent benchmarking, model comparisons, resource estimation, collaboration strategy comparison, quality policy testing, execution replay.
8. **Agent OS Federation** — trusted capability discovery, delegated execution and governed cross-environment collaboration.

---

## 15. Strategic Development Roadmap

This roadmap establishes the intended development sequence. It is not a fixed delivery schedule.

| Phase | Focus | Principal deliverable |
|---|---|---|
| 1 | Domain Architecture | Formal Agent OS Domain Model |
| 2 | Programming Language | AOL Language and Type System Specification |
| 3 | Compiler and Toolchain | Parser, Validator and Compiler |
| 4 | Core Runtime | Initial Agent OS Runtime |
| 5 | Event and State Infrastructure | Event Fabric and Durable Execution |
| 6 | Coordination Infrastructure | Objective and Collaboration Engine |
| 7 | Context Infrastructure | Context OS |
| 8 | Intelligence and Resources | ModelLattice Integration and Resource Manager |
| 9 | Quality Infrastructure | Quality Engine and Quality Gates |
| 10 | Adaptive Control | Dynamic Planning and Optimization |
| 11 | Developer Ecosystem | SDKs, CLI, APIs and Studio |
| 12 | Production Platform | SaaS, Self-hosted and Distributed Deployment |

### 15.1 Initial MVP Scope

The first meaningful implementation should demonstrate an end-to-end Agent Application supporting:

1. Declarative application definition.
2. Typed agent definitions.
3. Objective and work management.
4. At least two collaborating agents.
5. Artifact-based information exchange.
6. Event-driven state transitions.
7. ModelLattice integration.
8. Basic resource and budget management.
9. At least one independent quality gate.
10. Durable execution state and recovery.
11. External application invocation through an SDK or API.
12. Execution observability.

The MVP should demonstrate the **operating-system abstraction**, not merely a successful multi-agent demonstration.

---

## 16. Technology and Architecture Strategy

Technology selection should follow the domain architecture rather than dictate it. The initial engineering investigation should consider:

- .NET as a strong candidate for core platform services and SDK development.
- PostgreSQL for structured domain data and durable metadata.
- A durable event and messaging infrastructure.
- Object storage for artifacts and large execution outputs.
- Distributed execution hosts.
- MCP for external capability integration.
- REST and streaming APIs for application consumption.
- Container-based isolation where appropriate.

Existing **FlowOS** capabilities should be evaluated for reuse, particularly event infrastructure, state machines, workflow execution, persistence and long-running process management.

However, Agent OS must retain an independent domain model and public architecture. FlowOS should not become a mandatory dependency merely because some infrastructure is reusable.

---

## 17. Architectural Decisions Still Open

These are intentionally **not locked** and require dedicated design investigations before implementation.

| Topic | Outstanding question |
|---|---|
| AOL | Exact syntax, grammar, type system and compilation semantics |
| Objective Model | Objective decomposition and lifecycle |
| Work Model | Task generation, ownership and dependency semantics |
| Agent Model | Identity, autonomy and execution lifecycle |
| Collaboration | Negotiation, conflict resolution and delegation |
| Context OS | Memory architecture, consistency and sharing |
| Resource Manager | Optimization algorithms and economic models |
| Quality Engine | Evaluation methodology and acceptance semantics |
| Runtime | Agent isolation, migration and distributed execution |
| Event Fabric | Ordering, delivery and replay guarantees |
| Application Packaging | Package format and dependency resolution |
| Federation | Cross-platform identity, trust and execution |
| Developer Experience | Studio, SDK, CLI and deployment architecture |

---

## 18. Long-Term Success Criteria

Agent OS should ultimately be evaluated by its ability to:

1. Allow developers to express complex intelligent applications declaratively.
2. Execute applications without requiring developers to manually orchestrate every interaction.
3. Dynamically select and coordinate heterogeneous intelligent resources.
4. Manage context efficiently across multiple agents.
5. Optimize total execution economics without violating quality requirements.
6. Enforce verifiable quality requirements.
7. Recover from failures without losing logical execution continuity.
8. Support multiple programming languages and execution environments.
9. Run applications in managed, self-hosted and distributed environments.
10. Make intelligent application behavior observable, governable and reproducible.

---

## 19. Final Architectural Charter

> Agent OS is an objective-oriented, event-driven and declarative operating environment for intelligent applications.
>
> It provides a unified computing abstraction in which applications are composed of intelligent entities, capabilities, objectives, work, collaboration spaces, context, resources and quality contracts.
>
> The operating system manages the lifecycle and coordination of these entities through a governed, adaptive and distributed execution environment.
>
> Agents retain bounded autonomy in reasoning and collaboration, while the operating system maintains authoritative control over execution state, resource allocation, security, governance and application objectives.
>
> The platform separates application intent from execution strategy, enabling developers to design intelligent applications declaratively and deploy them across compatible execution environments.
>
> Its ultimate goal is to make the development and operation of complex intelligent systems systematic, composable, economically efficient, quality-controlled and infrastructure-independent.

**Document Status: Foundational Direction Established**

This charter is the baseline for subsequent Agent OS architecture specifications. Future design documents should refine and extend its concepts without silently changing the foundational decisions recorded here. Changes to locked decisions must go through an Architecture Decision Record (see [decisions/](decisions/)).
