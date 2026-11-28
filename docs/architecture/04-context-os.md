# Agent OS — Context OS Architecture

| Field | Value |
|---|---|
| Version | 0.4 (Draft; core decisions locked) |
| Date | 28 November 2026 |
| Status | Draft for architecture review |
| Baseline | [Charter v1.0](00-charter.md), [Domain Model v0.2](01-domain-model.md), [AOL v0.3](02-aol-language.md), [Runtime v0.3](03-runtime.md), [ADRs 0001–0017](decisions/README.md) |
| Roadmap phase | Phase 7 — Context Infrastructure (MVP subset needed from Phase 4) |
| Resolves (proposed) | Charter §17 "Context OS"; Domain Model Q5, Q6; Runtime Q8 |

---

## 0. How to Read This Document

### 0.1 Purpose

Context is what an agent knows at the moment it reasons. The charter makes context a first-class operating-system resource (Charter §10.2). This document defines how Agent OS builds, shares, limits, compresses, refreshes, protects and retires it: the **Context Service**, its data model, the resolution pipeline, memory, knowledge sources, consistency, invalidation, security and storage.

It refines Domain Model §7 (ContextSpace, ContextView, ContextPolicy, ContextResolver, Context, Memory, KnowledgeSource) and the Context and Memory interfaces of the AEE (Runtime §8.2). Ranking and summarization algorithms are treated as pluggable strategies; this document defines their contracts, not their internals.

### 0.2 Status markers

**[LOCKED]** restates a charter decision; **[LOCKED — ADR-NNNN]** is locked by that ADR (section detail beyond it stays proposed); **[PROPOSED]** is introduced here; **[OPEN]** is listed in §15.

### 0.3 Constraints inherited [LOCKED]

| Source | Constraint |
|---|---|
| Charter §10.2 | Context Space, Context View, Context Artifact, Context Policy, Context Resolver; manage relevance, construction, permissions, sharing, compression, freshness, provenance, synchronization and lifecycle |
| Charter §10.2 | Persistent knowledge, working memory, conversation history and temporary execution context are modeled separately |
| Domain Model §7.3 | Context delivered to an agent step is immutable and records exactly what it contained; memory moves to a wider scope only through promotion |
| ADR-0004 | Changes to authoritative runtime state go through admission |
| ADR-0005 | Default-deny; no automatic permission inheritance; authority never widens |
| ADR-0006 | Model-based evaluators should not share the producer's context |
| ADR-0009 | Artifact versions are immutable and content-addressed; labels never get less restrictive without declassification |
| ADR-0013 | Author instructions are trusted; runtime data is delimited and marked untrusted |
| ADR-0014 | Each step records its context snapshot ID in the step journal |
| ADR-0015 | Agents reach context only through the Context and Memory interfaces of their supervisor |
| ADR-0017 | Storage sits behind ports; the MVP uses PostgreSQL and object storage |

### 0.4 Decisions (summary)

| ID | Decision | Section | Status |
|---|---|---|---|
| CX-01 | Context entries are **references** to sources; summaries, chunks and embeddings are regenerable **derivatives** keyed by source content hash | §2.2 | LOCKED — [ADR-0018](decisions/0018-context-entries-and-derivatives.md) |
| CX-02 | Resolution is a fixed pipeline: **Scope → Authorize → Retrieve → Rank → Fit → Assemble → Record** | §3 | LOCKED — [ADR-0019](decisions/0019-context-resolution-pipeline-and-pushdown-authorization.md) |
| CX-03 | Authorization is applied **before** retrieval and ranking, inside the stores; nothing unauthorized is ever retrieved | §3.2 | LOCKED — [ADR-0019](decisions/0019-context-resolution-pipeline-and-pushdown-authorization.md) |
| CX-04 | Each step reads a **snapshot** of shared context as of one execution sequence number; others' writes become visible at the next step | §6.1 | LOCKED — [ADR-0020](decisions/0020-per-step-context-snapshots.md) |
| CX-05 | Private working memory and scratch are journaled by the supervisor, not kernel commands; anything another principal can see is written by command | §4.3 | LOCKED — [ADR-0021](decisions/0021-memory-write-paths.md) |
| CX-06 | Context budgets have three priority classes: **pinned** (never dropped), **required** (compressed before dropped), **optional** (ranked) | §3.5 | LOCKED — [ADR-0022](decisions/0022-budgeted-frames-and-compression.md) |
| CX-07 | Compression applies only to untrusted data, never to instructions, and every compressed entry records its fidelity and a way to expand it | §3.6 | LOCKED — [ADR-0022](decisions/0022-budgeted-frames-and-compression.md) |
| CX-08 | Access to knowledge sources is the **intersection** of the agent's grants and, where the source requires it, the initiating user's source permissions | §7.2 | LOCKED — [ADR-0023](decisions/0023-knowledge-access-intersection.md) |
| CX-09 | Conversation history is a projection of the Coordination Broker's interaction log, not a second store | §4.2 | LOCKED — [ADR-0021](decisions/0021-memory-write-paths.md) |
| CX-10 | Invalidation follows lineage: superseded or retracted sources mark derivatives and dependent consumers stale, and policy decides what happens next | §6.3 | LOCKED — [ADR-0024](decisions/0024-lineage-based-invalidation.md) |
| CX-11 | Evaluator context is built from the evaluator's own views and excludes the producer's working memory and conversation | §7.4 | LOCKED — [ADR-0025](decisions/0025-evaluator-context-isolation.md) |
| CX-12 | Frames are model-agnostic and ordered stable-first, so provider prompt caching can reuse prefixes without changing semantics | §3.7, §9.2 | Proposed (confirm with provider measurements) |
| CX-13 | Erasure of personal data uses crypto-shredding, so immutable records survive while their content becomes unreadable | §8.3 | Proposed (needs legal review, Q5) |

### 0.5 Revision history

| Version | Changes |
|---|---|
| 0.1 | Initial draft |
| 0.4 | CX-01 to CX-11 locked by ADR-0018 to ADR-0025; CX-12 and CX-13 stay proposed |
| 0.3 | Review fixes: live sources authorize at the source and are label-checked in the Tool Gateway; pinned inputs get a declarable fidelity floor; other principals' artifacts need `Passed`/`Waived` status unless the view includes drafts; gate subjects never use abstractive derivatives by default; frame reuse stops on invalidation or grant/profile change; derivatives only reachable through authorized entries; Context Artifact mapped; promotion syntax aligned with AOL; knowledge-maintenance budgets; event renamed `Context.BudgetExceeded` |
| 0.2 | Self-review fixes: writing to a shared space is a promotion (AOL `write` declares an ungated rule), so the domain invariant holds and `AddContextEntry` is removed; tool descriptions fetched at runtime from servers outside the package are untrusted; outputs from `agent-only` sources keep source labels; content hashes are keyed per tenant |

---

## 1. Goals and Non-Goals

### 1.1 Goals [PROPOSED]

1. **Right information, within budget.** Every step gets the most relevant permitted information that fits its token and cost budget.
2. **Nothing unauthorized, ever.** Permissions and labels are enforced before content is touched, not filtered after.
3. **Explainable.** For every step, it is possible to show exactly which entries, versions and derivatives the agent saw, and why each was included.
4. **Consistent enough to reason.** Concurrent agents see coherent snapshots, not half-applied updates.
5. **Fresh by declaration.** Views state how fresh information must be; the service either meets it or says it cannot.
6. **Economical.** Derived representations are reused, frames are ordered for cache reuse, and resolution itself is metered.
7. **Pluggable.** Retrieval stores, rankers and compressors are replaceable strategies behind stable contracts.

### 1.2 Non-goals [PROPOSED]

- A general-purpose search engine or document management system. Knowledge sources stay authoritative for their own content.
- Training or fine-tuning models on tenant data.
- Guaranteeing that a model *uses* the context it is given correctly. That is the job of quality gates.

---

## 2. Data Model

### 2.1 Context objects [PROPOSED]

Refines Domain Model §7.

| Object | Meaning |
|---|---|
| `ContextSpace` | A governed container of entries with an owner scope: `tenant`, `application`, `execution`, `collaboration-space` or `agent` |
| `ContextEntry` | A reference to one piece of information in a space: an artifact version, a memory record, a knowledge passage, an interaction, or a tool result |
| Context Artifact (Charter §10.2) | An artifact version used as context, i.e. an entry of kind `artifact`; not a separate object type |
| `Derivative` | A regenerable representation of a source: chunk, summary, embedding, extracted fields, translation |
| `ContextView` | A declared, permissioned projection over spaces for a consumer: sources, filters, freshness, budget, compression strategy |
| `ContextPolicy` | Rules for sharing, isolation, retention, redaction, compression, invalidation and promotion |
| `ContextFrame` | The immutable result of resolving one or more views for one agent step (Domain Model's `Context`) |
| `MemoryRecord` | A typed record of one of the four memory kinds (§4) |
| `KnowledgeSource` | An external or managed source the service retrieves from (§5) |

### 2.2 Entries are references; derivatives are cache (CX-01) [LOCKED — ADR-0018]

- A `ContextEntry` holds a **source reference** (for example `Ref<ResearchFindings>@v2`, a knowledge passage ID with source version, an interaction ID), the source's **content hash**, labels, provenance, `observedAt` and retention.
- A `Derivative` is keyed by **(source content hash, derivation method, method version)**. The same document chunked or summarized the same way is computed once per tenant and reused across executions.
- Derivatives are **never authoritative**. They can always be regenerated from the source. When the source changes, its hash changes, and old derivatives stop matching (§6.3).
- A derivative carries the **maximum label** of its inputs (ADR-0009). A summary of a confidential document is confidential.
- Derivatives are never read directly. A consumer reaches a derivative only through an entry it is authorized to read, so one cached derivative shared by entries in different spaces never grants access through either of them.

### 2.3 Entry attributes [PROPOSED]

| Attribute | Purpose |
|---|---|
| `kind` | `artifact`, `memory`, `knowledge`, `interaction`, `tool-result` |
| `source`, `contentHash` | What it refers to; integrity |
| `labels` | Tenant, sensitivity, residency, source-ACL tags, personal-data subject IDs |
| `trust` | `trusted` (author instructions only) or `untrusted` (all runtime data) (ADR-0013) |
| `provenance` | Producer principal, work item, capability, inputs, retrieval query |
| `qualityStatus` | For artifacts: `Unevaluated`, `Passed`, `Failed`, `Waived` |
| `observedAt`, `validUntil` | Freshness |
| `retention` | Retention class and expiry |
| `pin` | Whether the entry must be included whenever its view is resolved |

---

## 3. Resolution Pipeline (CX-02) [LOCKED — ADR-0019]

Every request for context, whether from the standard reasoning loop, a behavior extension, an evaluator or the planner, runs the same pipeline.

```mermaid
flowchart LR
    A[Scope<br/>which spaces & sources] --> B[Authorize<br/>effective access filter]
    B --> C[Retrieve<br/>candidates per source]
    C --> D[Rank<br/>relevance scoring]
    D --> E[Fit<br/>budget packing & compression]
    E --> F[Assemble<br/>structured frame]
    F --> G[Record<br/>snapshot ID → step journal]
```

### 3.1 Scope [PROPOSED]

The view determines which spaces and knowledge sources are candidates, plus fixed inputs: the assignment's input artifacts, the agent's working memory, the space conversation and any pinned entries. The snapshot sequence number for shared execution state is fixed here (§6.1).

Artifacts produced by **other** principals are in scope only if their quality status is `Passed` or `Waived`, unless the view explicitly opts in with `include drafts`. This enforces ADR-0009 at scope time instead of relying on ranking to push drafts down. An agent always sees its own drafts.

### 3.2 Authorize (CX-03) [LOCKED — ADR-0019]

- The consumer's **effective access** is computed once per resolution: the agent's grants and autonomy (ADR-0005), the view's own filters, tenant/environment policies, residency rules and, for knowledge sources that require it, the initiating user's source permissions (§7.2).
- This access is turned into a **filter that is pushed down into every store** (metadata query, vector search, full-text search, connector query). Unauthorized content is never retrieved, scored, embedded on the fly or summarized for this consumer.
- Post-filtering (retrieve broadly, then drop what is forbidden) is not allowed. It leaks information through ranking, counts and timing, and it breaks as soon as one code path forgets the filter.
- **Live sources** cannot evaluate Agent OS filters. For them, the pushed-down filter is the source's own authorization: the query runs under the identity its access mode requires (§7.2). Results are labelled and checked against the consumer's clearance inside the Tool Gateway, before they reach the resolver, so nothing above clearance is ever ranked, counted or compressed. Because this relies on the source enforcing its own permissions, policy MAY forbid live sources in views above a given sensitivity.

### 3.3 Retrieve [PROPOSED]

Candidates come from several retrieval modes, combined:

| Mode | Used for |
|---|---|
| Direct | Assignment inputs, pinned entries, explicit references (`Ref<A>`) |
| Structural | Entries linked to the same objective, work item, space or artifact lineage |
| Lexical | Full-text search over chunks |
| Semantic | Vector similarity over embedding derivatives |
| Live | Query a knowledge source at resolution time (connector or MCP resource) |
| Temporal | Most recent N interactions or memory records |

Retrieval operations that need a model (query embeddings, rerankers) go through the Inference Gateway and are metered against the step's budget (ADR-0015, ADR-0007).

### 3.4 Rank [PROPOSED]

The ranker assigns each candidate a relevance score. The standard ranker combines:

- **Explicitness**: direct inputs and pinned entries outrank everything retrieved.
- **Structure**: closeness in the objective/work/lineage graph.
- **Semantics**: lexical and vector scores, optionally reranked.
- **Authority**: accepted artifacts outrank unevaluated ones; curated knowledge outranks scratch.
- **Recency and freshness**: newer observations win when content overlaps.
- **Diversity**: near-duplicates are collapsed.

Rankers are strategies behind a `Ranker` contract (`rank(candidates, request) → scored candidates with reasons`). Every score keeps its reason so the Explain API can say why an entry was included. Learned or feedback-driven ranking is [OPEN] (§15, Q1).

### 3.5 Fit (CX-06) [LOCKED — ADR-0022]

Views declare a budget (tokens, and optionally cost and latency for resolution). The fitter packs entries into it in three classes:

| Class | Content | When it does not fit |
|---|---|---|
| **Pinned** | Entries the view or policy marks as mandatory (assignment inputs, safety notes, contract criteria) | Resolution **fails** with `Context.BudgetExceeded`; never silently dropped |
| **Required** | Entries the view requires but allows compressing | Compressed (§3.6); if still too large, resolution fails |
| **Optional** | Ranked retrieved candidates | Included by rank until the budget is used; the rest are listed as omitted |

Pinned entries are included at `exact` fidelity by default. A view may declare a lower **fidelity floor** for inputs that can be large, for example `pin inputs fidelity extractive`, or `fidelity reference` for a dataset the agent should open with `expand` or a tool. Pinned content is never degraded below its declared floor. The compiler warns when a pinned input type has no size bound and no floor.

A failed resolution is an explicit, recorded outcome. The reasoning loop can then request a larger budget (a Resource Interface command, subject to admission), narrow the task, or report failure. It never proceeds on silently truncated mandatory context.

### 3.6 Compression (CX-07) [LOCKED — ADR-0022]

- Compression strategies: extractive selection, abstractive summary (model-based), structured extraction (fields only), and reference-only (title plus an expand handle).
- Compression applies only to **untrusted data**. Instructions (role, rubrics, templates) are never compressed, rewritten or summarized by the OS.
- A compressed entry records its strategy, its fidelity class (`exact`, `extractive`, `abstractive`, `reference`), its source and an **expand handle**. The agent can call `expand(entry)` through the Context Interface to read more, within its budget.
- Abstractive summaries are derivatives (CX-01): computed once, reused, labelled with their inputs' maximum label, and regenerated when the source changes.
- Views and contracts may forbid lossy compression for specific entry types, for example "legal clauses must be exact".

### 3.7 Assemble (CX-12) [PROPOSED]

The frame is a structured, **model-agnostic** document. Rendering it into a specific provider's prompt format is the job of the reasoning loop and the gateway's provider adapter.

| Section (in order) | Trust | Stability across steps |
|---|---|---|
| 1. Instructions (role, guidance, rubric) | Trusted | Stable for the assignment |
| 2. Capabilities and tools available | Trusted when declared in the package; untrusted when a description is fetched at runtime from a server outside the package | Stable unless profile changes |
| 3. Assignment (task, expected outputs, acceptance criteria) | Trusted | Stable for the assignment |
| 4. Pinned inputs | Untrusted data | Stable for the assignment |
| 5. Retrieved knowledge and artifacts | Untrusted data | Changes per step |
| 6. Conversation (space interactions) | Untrusted data | Grows per step |
| 7. Working memory | Untrusted data (agent's own notes) | Changes per step |

Capability descriptions generated into the package (ADR-0012) count as author-reviewed and trusted. Tool descriptions that an MCP server or API supplies at runtime are third-party text and a known injection route, so they are presented as untrusted data alongside the trusted capability signature.

Every untrusted entry is a delimited data segment with its provenance and trust level (ADR-0013). The stable-first order lets providers reuse cached prompt prefixes across steps, which lowers cost and latency without changing what the model is given (§9.2).

### 3.8 Record [PROPOSED]

The resolver stores the frame's **manifest**: snapshot ID, the views resolved, every included entry with source version and content hash, every derivative used, the omitted candidates with reasons, budget usage and resolution cost. The supervisor writes the snapshot ID into the step journal (ADR-0014). Frame manifests are retained with the journal; frame *content* is reconstructible from the manifest as long as the referenced sources are retained (§8).

---

## 4. Memory

### 4.1 Four kinds [LOCKED kinds, PROPOSED realization]

| Kind | Scope | Written by | Lifetime | Store |
|---|---|---|---|---|
| `Knowledge` | Tenant, application, persistent agent | Promotion commands; knowledge-source sync | Long-lived, curated, versioned | Context store + indexes |
| `Working` | One agent in one assignment | The agent, via the Memory Interface | Until the assignment ends; carried by checkpoints | Supervisor journal + context store |
| `Conversation` | Collaboration space or agent–human channel | Interactions (kernel commands, via the Coordination Broker) | Execution, then retention policy | Projection of the interaction log |
| `ExecutionScratch` | One agent instance | The agent | Discarded at instance termination unless checkpointed | Supervisor-local |

### 4.2 Conversation is a projection (CX-09) [LOCKED — ADR-0021]

The Coordination Broker's interaction log is the single source of truth for conversation (Runtime §6.4). The Context Service builds conversation entries from it (by interaction ID and sequence) and maintains derivatives such as rolling summaries of long threads. There is no second, divergent copy of conversation history.

### 4.3 Who writes what, and how (CX-05) [LOCKED — ADR-0021]

| Write | Mechanism | Why |
|---|---|---|
| Working memory and scratch | Memory Interface → supervisor → step journal and context store, **no kernel command per write** | Private to the agent; high volume; not used by the OS to make decisions; recorded in the journal so it is recoverable and auditable |
| Publishing an artifact | `PublishArtifact` command | Visible to others |
| Posting to a space | `PostInteraction` command | Visible to others |
| Adding anything to a shared context (execution, space, application, tenant) | `PromoteMemory` command, gated or ungated per the rule (§4.4) | Moves information from the writer's private scope to a wider one |
| Forgetting / redacting | `RedactContextEntry` command | Changes shared state; audited |

This is consistent with ADR-0004: private working memory is agent state, not authoritative execution state. The moment any other principal could read it, the write is a command and passes admission.

### 4.4 Promotion [LOCKED — ADR-0021]

- Promotion is the **only** path from a narrower scope to a wider one (Domain Model §7.3): working memory to execution context, execution context to application knowledge, application knowledge to tenant knowledge.
- A promotion rule in a context policy names what may be promoted, from where to where, and under which condition, for example `promote ResearchFindings to application when accepted` (AOL §4.7). The condition MAY bind a quality gate.
- Writing directly into a shared space is also a promotion. An agent's `write Research` clause (§11) declares an **ungated** promotion rule from that agent's private scope into the `Research` space. Without such a rule, no write into a shared space is possible.
- The promoted record keeps provenance back to its source and the gate verdict that admitted it.
- Promotion never lowers labels. Moving confidential content into a broader space requires an authorized declassification (ADR-0009).

### 4.5 Persistent agent memory [PROPOSED]

Persistent agents (Domain Model §4.6) keep an agent-scoped knowledge space that survives executions. Writes to it are promotions from the agent's working memory at the end of an assignment, governed by the agent's context policy. Consolidation (merging, deduplicating and expiring long-term memories) runs as a background maintenance task under the agent's budget. Its algorithms are [OPEN] (§15, Q4).

---

## 5. Knowledge Sources

### 5.1 Source types [PROPOSED]

| Type | Examples | Access |
|---|---|---|
| Document store | File shares, wikis, object storage, document management systems | Indexed |
| Structured data | Databases, data warehouses, CRMs | Live query (capability-backed) or extracted |
| Search | Enterprise search, web search | Live |
| MCP resources | Resources exposed by MCP servers | Live or indexed |
| Agent OS internal | Artifacts and knowledge from other applications in the tenant | Indexed, by policy |

### 5.2 Sync modes and freshness [PROPOSED]

| Mode | Behaviour | Freshness |
|---|---|---|
| **Indexed** | Background sync builds entries and derivatives; incremental by watermark or change feed | Bounded by sync interval; `observedAt` per entry |
| **Live** | Queried during resolution through the Tool Gateway | Current at resolution time; adds latency and cost |
| **Hybrid** | Indexed for retrieval, live re-check of top candidates' freshness | Near-current for what is actually used |

Views declare freshness (`fresh within 7 days`). If an indexed entry is too old, the resolver re-checks it live when the source allows, or excludes it and records why. It never presents stale content as fresh.

### 5.3 Connectors [PROPOSED]

Knowledge sources are bound per environment (`requires source docs: DocumentStore`, AOL §4.7). Connectors run behind the Tool Gateway (ADR-0015), which holds their credentials. Sync jobs are system work charged to a tenant- or deployment-level budget designated for knowledge maintenance (ADR-0007), not to individual executions.

---

## 6. Consistency, Sharing and Invalidation

### 6.1 Snapshot reads per step (CX-04, resolves Domain Model Q5) [LOCKED — ADR-0020]

- Shared **execution-scoped** context (artifacts, space conversation, shared execution entries) is read as of the execution **sequence number** fixed at the start of resolution. Everything committed up to that sequence is visible; nothing after it is.
- Writes by other agents during a step become visible at the agent's **next** step. Nothing changes under an agent mid-step.
- An agent that needs newer information mid-step can re-resolve, which creates a new frame with a new snapshot and is recorded as such.
- **Wider-scope** knowledge (application and tenant) is eventually consistent across executions. Its staleness is bounded by the view's declared freshness, not by a global snapshot.

This gives each step a coherent view, keeps frames reproducible (the snapshot ID plus sequence number identifies exactly what was visible), and matches the per-execution total order of ADR-0003 and ADR-0016.

### 6.2 Sharing patterns [PROPOSED]

| Pattern | Mechanism |
|---|---|
| Private | Agent-scoped space; only the agent's views include it |
| Team | Collaboration-space context, readable by members |
| Execution | Execution-scoped space, readable by agents of the execution subject to labels |
| Application | Application knowledge, readable by executions of the application by policy |
| Tenant | Tenant knowledge, readable across applications by policy |
| Handoff | On delegation, the delegator selects a **handoff view** (a subset of what it can see); the delegatee receives only that, within the delegation's authority (ADR-0005) |

### 6.3 Invalidation by lineage (CX-10) [LOCKED — ADR-0024]

- When a source changes (new artifact version supersedes the old, a knowledge document is edited or retracted, a memory record is redacted), its content hash changes or a tombstone is recorded.
- The Context Service walks **lineage**: derivatives keyed to the old hash become stale; entries that referenced it are marked superseded; frames that included it are flagged in their manifests.
- It emits `Context.Invalidated` for each affected consumer: work items that consumed the source as input (Domain Model §5.4), spaces that hold it, promoted knowledge derived from it.
- What happens next is **policy**, not automatic re-execution: notify, mark the downstream work for review, re-run, or ignore. The default for accepted downstream outputs is to flag them for review.

---

## 7. Security and Isolation

### 7.1 Labels and access [LOCKED — ADR-0005, ADR-0009]

Every entry and derivative carries labels. Access requires the consumer's effective authority to cover all of an entry's labels. Derivatives inherit the maximum label of their inputs. Labels are part of the pushed-down filter (§3.2).

### 7.2 Initiator permissions for knowledge sources (CX-08) [LOCKED — ADR-0023]

Enterprise knowledge often has its own permissions (document ACLs). An agent acting for a user must not reveal documents that user cannot read, and must not read documents its own grants do not cover. Therefore, for sources configured with `access: on-behalf-of-initiator`:

> effective access = agent's grants ∩ the initiating principal's permissions in the source

Source ACLs are mirrored as labels at sync time (and re-checked live where the source supports it). Access is never the union of agent and user permissions. For sources configured `access: agent-only`, only the agent's grants apply; whatever the agent produces from them carries the source labels (ADR-0009), so the outputs are readable only by principals cleared for those labels, including the initiator. How identity is propagated to each source type is [OPEN] (§15, Q6).

### 7.3 Untrusted data handling [LOCKED — ADR-0013]

All runtime data in a frame is delimited and marked untrusted with provenance. Additionally [PROPOSED]:

- Content from external sources (web, email, third-party documents) carries an `external` provenance flag that rankers and policies can use, for example to exclude it from views of agents with external write effects.
- The resolver strips or neutralizes markup that could break segment delimiting before assembling the frame.

### 7.4 Evaluator context (CX-11) [LOCKED — ADR-0025]

To support independent evaluation (ADR-0006), the Quality Engine resolves evaluator frames from the **evaluator's own views**: the subject artifact, the contract's declared inputs and the rubric. Evaluator frames MUST NOT include the producer's working memory, scratch or private conversation. They MAY include the shared space conversation only when the contract explicitly allows it. The gate subject and contract inputs are given at `exact` or `extractive` fidelity; abstractive derivatives of them are not used for mandatory gates unless the contract allows it, because a model-written summary could carry that model's errors into the independent check. The frame manifest proves what the evaluator saw.

### 7.5 Tenant isolation [PROPOSED]

Context spaces, derivatives and indexes are partitioned by tenant. Derivative reuse (CX-01) happens only within a tenant. There is no cross-tenant retrieval; shared public knowledge, if offered later, is a separate, explicitly subscribed source [OPEN] (§15, Q7).

---

## 8. Lifecycle, Retention and Erasure

### 8.1 Retention classes [PROPOSED]

| Class | Default | Examples |
|---|---|---|
| Ephemeral | Deleted at instance termination | Execution scratch |
| Execution | Retained for the execution's retention period | Working memory checkpoints, execution context, frame manifests |
| Curated | Retained until superseded or removed | Application and tenant knowledge |
| Source-bound | Follows the knowledge source; removed when the source removes it | Indexed documents and their derivatives |
| Audit | Retained per audit policy | Frame manifests referenced by audit records and gate evidence |

Defaults per jurisdiction are [OPEN] (Runtime Q12).

### 8.2 Expiry and cleanup [PROPOSED]

Expired entries are tombstoned, then purged with their derivatives. Indexes are updated through the same lineage walk as invalidation (§6.3). Purging an entry referenced by a retained frame manifest keeps the manifest (IDs, hashes, labels) but not the content.

### 8.3 Erasure and immutability (CX-13) [PROPOSED]

Immutable artifacts (ADR-0009), frame manifests and evidence conflict with the right to erasure of personal data. The proposal is **crypto-shredding**:

- Content that contains personal data is encrypted with a key scoped to the data subject (or to a small group of subjects), in addition to the tenant key.
- Erasure destroys that key. Records, hashes, lineage and audit entries remain intact; the content becomes permanently unreadable.
- Derivatives of that content are purged and not regenerated.
- Content hashes are **keyed per tenant** (a keyed hash rather than a plain one). Content addressing and deduplication still work within the tenant (ADR-0009), but a retained hash cannot be used to confirm a guessed value of erased personal data.

This needs legal review per jurisdiction before it is locked [OPEN] (§15, Q5).

---

## 9. Performance and Cost

### 9.1 Metering [PROPOSED]

Resolution cost (embedding queries, reranking, live queries, abstractive compression) is metered through the gateways and charged to the step's budget. Background work (sync, indexing, consolidation, derivative generation) is charged to the designated knowledge-maintenance budgets (§5.3). Frame manifests record resolution cost, so the cost of context is part of the cost of the outcome.

### 9.2 Reuse [PROPOSED]

- **Derivative reuse** across executions within a tenant (CX-01).
- **Frame reuse** across steps of one assignment: sections 1–4 (§3.7) usually do not change, so later steps resolve only the changing sections and the frame records a reference to the unchanged ones. Reuse ends as soon as a referenced entry is invalidated (§6.3) or the agent's grants or profile change; the next step then resolves in full.
- **Provider prefix caching**: stable-first ordering lets providers reuse cached prefixes. This does not change model inputs, so it does not affect gate independence. It is distinct from response caching, which stays off by default (Runtime §9.2).

### 9.3 Targets [PROPOSED]

Non-binding initial targets: p95 resolution under 1.5 s for indexed sources, excluding live queries and abstractive compression; derivative cache hit rate above 70% for repeated documents within a tenant.

---

## 10. Interfaces

### 10.1 Context Interface (AEE) [PROPOSED]

| Operation | Description |
|---|---|
| `resolve(views, hints)` | Run the pipeline and return a frame and its snapshot ID. `hints` may add a query or focus but never widen scope |
| `search(query, view)` | Agent-initiated retrieval within a view's scope, returning entries (counts against the step budget) |
| `expand(entry, budget)` | Read more of a compressed or reference-only entry |
| `explain(frame)` | Return inclusion reasons and omitted candidates |

### 10.2 Memory Interface (AEE) [PROPOSED]

| Operation | Description |
|---|---|
| `note(record)` / `read(filter)` | Write and read working memory (journaled, CX-05) |
| `scratch.*` | Instance-local scratch operations |
| `propose(promotion)` | Issue a `PromoteMemory` command |
| `forget(record)` | Remove own working-memory records |

### 10.3 Service ports [PROPOSED]

| Port | Contract | MVP implementation |
|---|---|---|
| Context metadata store | Entries, spaces, labels, manifests, lineage | PostgreSQL |
| Content store | Source content and large derivatives | Artifact Service / object storage |
| Lexical index | Full-text search with pushed-down filters | PostgreSQL full-text search |
| Vector index | Similarity search with pushed-down filters | PostgreSQL vector extension |
| Ranker | `rank(candidates, request)` | Standard hybrid ranker |
| Compressor | `compress(entry, strategy, budget)` | Extractive + model-based summary |
| Connector | `sync(source)`, `query(source, request)` | Document store + MCP resources |

Running the MVP's indexes inside PostgreSQL keeps permission filters and metadata in the same transactionally consistent store (ADR-0017). Dedicated search or vector engines can replace these ports later if they support equivalent pushed-down filtering.

---

## 11. AOL Surface

Context in AOL is declared, not programmed (AOL §4.2, §4.7). Extending the Market Brief example:

```aol
application MarketBrief {
  requires source marketDocs: DocumentStore

  context Research scope execution {
    promote ResearchFindings to MarketKnowledge when accepted
    retain 30 days
  }

  context MarketKnowledge scope application {
    from marketDocs access on-behalf-of-initiator
    retain until superseded
  }
  …
}

agent Researcher {
  context {
    pin inputs
    read MarketKnowledge limit 40k tokens fresh within 7 days
    search MarketKnowledge
    write Research
  }
}

agent Writer {
  context {
    pin inputs
    read Team.conversation last 20
    read Research limit 60k tokens compress extractive
  }
}
```

`write Research` declares the ungated promotion rule that lets the Researcher add entries to the `Research` space (§4.4). The compiler checks that views only reference spaces the agent's scope and grants can reach, that promotion rules name existing artifact types and gates, and that pinned content can fit in the declared budget where sizes are known statically.

---

## 12. Events and Commands

Additions to the domain catalog (Domain Model §13). Routine resolutions are recorded in the step journal, not emitted as kernel events, to avoid an event per step.

| Commands | Events |
|---|---|
| `PromoteMemory`, `RedactContextEntry`, `SyncKnowledgeSource`, `DeclassifyEntry` | `ContextEntry.Added` (from sync), `ContextEntry.Redacted`, `Memory.Promoted`, `Context.Invalidated`, `KnowledgeSource.Synced`, `KnowledgeSource.SyncFailed`, `Context.BudgetExceeded` (recorded and emitted when it blocks a step) |

---

## 13. Context OS MVP Subset

Aligned with Domain Model §14.1, AOL §13 and Runtime §16:

- Execution and collaboration-space scopes; `Working` and `Conversation` memory; scratch.
- Artifacts and interactions as entries; derivatives for chunks and embeddings.
- Full pipeline with pushed-down authorization, standard hybrid ranker (direct, structural, lexical, vector), three-class budget fitting, extractive compression, model-based summary for conversation only.
- Stable-first frames with manifests recorded in the step journal.
- Snapshot reads per step; invalidation flags for superseded artifact versions.
- Evaluator frames built from evaluator views only.
- Optional for MVP exit: one indexed document-store source with `agent-only` access.
- Ungated promotion (`write`) into execution and space scopes.
- Deferred: gated promotion, application and tenant knowledge, on-behalf-of-initiator access, live sources, persistent agent memory, consolidation, crypto-shredding.

---

## 14. Worked Example: One Writer Step

1. The Writer's instance starts a step for `compose`. The supervisor calls `resolve([Writer.views])`.
2. **Scope**: inputs pin `ResearchFindings@v1`; views add `Team.conversation last 20` and `Research` (execution space); snapshot fixed at execution sequence 184.
3. **Authorize**: Writer's grants cover the execution's `internal` label; filter pushed into the stores.
4. **Retrieve**: direct (findings), temporal (12 interactions), structural (Researcher's notes promoted to `Research`).
5. **Rank**: findings pinned; Researcher's notes ranked by relevance to the assignment.
6. **Fit**: 60k budget; findings 18k (pinned), conversation 6k, notes 41k, too large, so notes are compressed extractively to 30k and two low-ranked notes omitted.
7. **Assemble**: instructions, tools, assignment, findings, notes, conversation, working memory; all data segments marked untrusted with provenance.
8. **Record**: manifest `ctx_…` with sequence 184, entries, hashes, omissions; the supervisor journals the snapshot ID.
9. Meanwhile the Researcher publishes `ResearchFindings@v2` (for example after a revision of `gather`). The Writer's step continues on v1; at the next step the resolver sees v2, and `Context.Invalidated` flags the draft brief built on v1. The application's policy decides to request a revision.

---

## 15. Open Questions

| # | Question | Resolve in |
|---|---|---|
| Q1 | Learned or feedback-driven ranking, and how to avoid feedback loops | Context OS v0.2 / Resource & Quality Architecture |
| Q2 | Measuring summarization fidelity; when abstractive compression is acceptable for gated work | Resource & Quality Architecture — proposed in [05-resource-quality.md §9.4](05-resource-quality.md) |
| Q3 | Choice of embedding models, multilingual handling, and re-embedding migrations when models change | ADR when implementing the vector port |
| Q4 | Long-term memory consolidation for persistent agents | Context OS v0.2 |
| Q5 | Crypto-shredding as the erasure mechanism, per jurisdiction | Legal and security review, then ADR |
| Q6 | Identity propagation for `on-behalf-of-initiator` per source type (delegated tokens, ACL mirroring, live checks) | Security design |
| Q7 | Shared or public knowledge across tenants (marketplace sources) | Product decision |
| Q8 | Multimodal content (images, audio, tables) as entries and derivatives | Context OS v0.2 |
| Q9 | Context across federated installations | Federation design |
| Q10 | Retention cost of frame manifests at scale, and summarizing old manifests | Runtime v0.4 |

---

## 16. Traceability

| Requirement | Where addressed |
|---|---|
| Charter §10.2 Context Space, View, Artifact, Policy, Resolver | §2, §3 |
| Charter §10.2 Relevance | §3.4 |
| Charter §10.2 Construction | §3 |
| Charter §10.2 Permissions | §3.2, §7 |
| Charter §10.2 Sharing | §6.2 |
| Charter §10.2 Compression | §3.6 |
| Charter §10.2 Freshness and synchronization | §5.2, §6.1 |
| Charter §10.2 Provenance | §2.3, §3.8 |
| Charter §10.2 Lifecycle | §8 |
| Charter §10.2 Separate memory kinds | §4.1 |
| Charter §14.4 Total cost of outcome | §9.1 |
| Domain Model §7.3 Immutable frames; promotion only | §3.8, §4.4 |
| Domain Model Q5 Consistency of shared context | §6.1 |
| Domain Model Q6 Relevance, compression, invalidation | §3.4, §3.6, §6.3 (contracts; algorithms remain open) |
| Runtime Q8 Context Service storage and consistency | §6.1, §10.3 |
| ADR-0004 Admission | §4.3 |
| ADR-0005 Default-deny, no widening | §3.2, §6.2, §7.2 |
| ADR-0006 Evaluator independence | §7.4 |
| ADR-0009 Label propagation | §2.2, §4.4, §7.1 |
| ADR-0013 Untrusted data | §3.7, §7.3 |
| ADR-0014 Snapshot ID in step journal | §3.8 |
| ADR-0015 Interfaces only; connectors behind Tool Gateway | §5.3, §10 |
| ADR-0017 Ports; PostgreSQL MVP | §10.3 |
