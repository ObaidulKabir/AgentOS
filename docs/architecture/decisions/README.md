# Architecture Decision Records

The charter ([00-charter.md](../00-charter.md)) locks a set of foundational decisions (Charter §3). Those decisions, and any later decision promoted from **[PROPOSED]** to **[LOCKED]**, change only through an ADR in this folder.

## When to write an ADR

- Changing or reversing a charter §3 locked decision.
- Promoting a **[PROPOSED]** decision (e.g. `DM-01`…`DM-11` in the domain model) to **[LOCKED]**.
- Resolving an item from Charter §17 or a document's open-questions table.
- Any technology choice that would be expensive to reverse (storage engine, event infrastructure, language runtime).

## Process

1. Copy the template below to `NNNN-short-title.md` (next free number).
2. Status starts as `Proposed`. Link it from the document(s) it affects.
3. After review, set `Accepted` (or `Rejected`) and update the affected document's status markers in the same change.
4. Superseding an accepted ADR: write a new ADR and set the old one to `Superseded by NNNN`.

## Template

```markdown
# NNNN — Title

| Field | Value |
|---|---|
| Status | Proposed \| Accepted \| Rejected \| Superseded by NNNN |
| Date | YYYY-MM-DD |
| Affects | e.g. Charter §3 "Coordination"; Domain Model DM-04 |

## Context
What problem or open question forces a decision, and what constraints apply.

## Decision
The decision, stated in one or two sentences, then details.

## Alternatives considered
Each option with the reason it was not chosen.

## Consequences
What becomes easier, what becomes harder, and what follow-up work it creates.
```

## Index

| ADR | Title | Locks | Status |
|---|---|---|---|
| [0001](0001-three-tier-identity.md) | Three-tier identity: Definition, Logical Entity, Instance | DM-01 | Accepted |
| [0002](0002-immutable-definitions-and-version-pinning.md) | Immutable published definitions, identity references and version pinning | DM-02, DM-03, RT-12 | Accepted |
| [0003](0003-execution-consistency-and-single-owner.md) | Execution consistency boundary, single fenced owner, atomic state-and-event commits | DM-04, RT-01, RT-02 | Accepted |
| [0004](0004-admission-of-all-state-changes.md) | All state changes go through one admission pipeline | DM-05, AOL-07, RT-04 | Accepted |
| [0005](0005-default-deny-and-non-widening-delegation.md) | Default-deny authority; delegation and composition never widen it | DM-06 | Accepted |
| [0006](0006-quality-dominance-and-independent-gates.md) | Mandatory quality dominates optimization; independent mandatory gates | DM-07, DM-11 | Accepted |
| [0007](0007-hierarchical-reserve-commit-budgets.md) | Hierarchical, multi-dimensional budgets with reserve/commit | DM-08 | Accepted |
| [0008](0008-modellattice-anti-corruption-layer.md) | ModelLattice anti-corruption layer with local projections | DM-09 | Accepted |
| [0009](0009-immutable-content-addressed-artifacts.md) | Immutable, content-addressed artifacts passed by reference | DM-10 | Accepted |
| [0010](0010-aol-total-specification-language.md) | AOL is a total, pure specification language; imperative code in host-language extensions | AOL-01, AOL-08 | Accepted |
| [0011](0011-canonical-specification-model.md) | Canonical Specification Model as source of truth; one declaration, one domain object | AOL-02, AOL-09 | Accepted |
| [0012](0012-aol-nominal-type-system.md) | Nominal type system with refinements, units and no null | AOL-04 | Accepted |
| [0013](0013-typed-instructions-and-untrusted-data.md) | Typed instructions; interpolated runtime data marked untrusted | AOL-06 | Accepted |
| [0014](0014-durable-steps-journal-and-reconciliation.md) | Durable journaled steps, reconciliation of unknown outcomes, durable timers | RT-05, RT-11, RT-13 | Accepted |
| [0015](0015-capability-mediated-aee-and-gateways.md) | Agents reach the world only through the AEE supervisor and two gateways | RT-06, RT-07 | Accepted |
| [0016](0016-event-delivery-guarantees.md) | Event Fabric delivery, ordering, replay and versioning guarantees | RT-03 | Accepted |
| [0017](0017-ports-and-postgresql-first-mvp.md) | Infrastructure behind ports; PostgreSQL-first MVP; FlowOS behind ports only | RT-09 | Accepted |
| [0018](0018-context-entries-and-derivatives.md) | Context entries are references; derivatives are regenerable cache reached only through authorized entries | CX-01 | Accepted |
| [0019](0019-context-resolution-pipeline-and-pushdown-authorization.md) | One context resolution pipeline with authorization pushed down before retrieval | CX-02, CX-03 | Accepted |
| [0020](0020-per-step-context-snapshots.md) | Each agent step reads a snapshot of shared context | CX-04 | Accepted |
| [0021](0021-memory-write-paths.md) | Memory write paths: private memory journaled, shared writes are commands, one conversation source (clarifies 0004) | CX-05, CX-09 | Accepted |
| [0022](0022-budgeted-frames-and-compression.md) | Pinned, required and optional context classes; compression of data only, with recorded fidelity | CX-06, CX-07 | Accepted |
| [0023](0023-knowledge-access-intersection.md) | Knowledge-source access is the intersection of agent and initiator permissions | CX-08 | Accepted |
| [0024](0024-lineage-based-invalidation.md) | Invalidation follows lineage; policy decides the response | CX-10 | Accepted |
| [0025](0025-evaluator-context-isolation.md) | Evaluator context isolated from the producer, with faithful copies of the subject (extends 0006) | CX-11 | Accepted |
| [0026](0026-two-stage-selection-and-allocation-timescales.md) | Two-stage selection at three timescales, with a joint evaluator plan | RQ-01, RQ-02 | Accepted |
| [0027](0027-optimize-expected-cost-of-accepted-outcome.md) | Optimize the expected cost of an accepted outcome; lexicographic default; uncertainty-aware success constraints | RQ-04, RQ-05 | Accepted |
| [0028](0028-estimates-and-safe-learning.md) | Estimates as distributions learned from per-tenant history; evaluator-gaming safeguard; people never ranked | RQ-03, RQ-13 | Accepted |
| [0029](0029-adaptive-changes-at-step-boundaries.md) | Adaptive changes at step boundaries, with hysteresis, as admitted commands | RQ-06 | Accepted |
| [0030](0030-independence-levels.md) | Four independence levels; mandatory model-evaluated criteria default to L2 | RQ-07 | Accepted |
| [0031](0031-evaluation-order-verdicts-and-calibration.md) | Evaluation order, verdict semantics and evaluator calibration | RQ-08, RQ-09 | Accepted |
| [0032](0032-remediation-feedback-as-untrusted-data.md) | Remediation feedback is structured and delivered as untrusted data | RQ-10 | Accepted |
| [0033](0033-response-caching-policy.md) | Response caching off by default; never for mandatory evaluation or remediation | RQ-12 | Accepted |
| [0034](0034-human-review-resource-pools.md) | Human reviewers and approvers are governed resource pools | RQ-11 | Accepted |
| [0035](0035-expression-language-cel.md) | AOL expressions use CEL semantics and checked AST, with an Agent OS–owned .NET evaluator | AOL-05 (AOL Q1) | Accepted, validation spike pending |
| [0036](0036-durable-execution-built-on-kernel.md) | Durable step execution built on the kernel, not an external workflow engine | Runtime Q1 | Accepted, validation spike pending |
| [0037](0037-autonomy-action-vocabulary-mapping.md) | AOL autonomy and policy verbs map one-to-one onto kernel admission actions; fixes the `call` collision | RT-14 | Proposed |
| [0038](0038-pluggable-offering-sources.md) | Model offerings come from pluggable sources (ModelLattice, file, later providers) through one local projection; amends ADR-0008 | DM-09 | Accepted |
| [0039](0039-tool-gateway-and-capability-invocation.md) | Tool calls go through an admitted `InvokeCapability` command and the Tool Gateway, journaled before sending; HTTP first, then MCP | RT-06, RT-07, §9.3 | Accepted; kernel, journal, gateways and tool loop built; CLI wiring pending |
| [0040](0040-mcp-tool-transport.md) | MCP tools are called through the Tool Gateway over Streamable HTTP, with the same address rules; stdio waits for its own decision | RT-07, §9.3 | Accepted, built |
| [0041](0041-artifact-references-and-versions.md) | Artifact references pin a version by content hash; a model call records the versions it reads; revisions append versions | DM-10, AOL §4.4, §4.6, Runtime §8.2 | Accepted, built in part |
| [0042](0042-shared-directed-space-and-conversation.md) | A directed space is an execution-scoped record of interactions, posted as admitted commands; message rights come from autonomy and membership | DM §6.1 to §6.3, AOL §4, Runtime §6.4 | Accepted, built in part |
| [0043](0043-agent-proposed-work-splits.md) | An agent may split its own open work item into dependent items under `work.split`, limited by the depth in its autonomy; the parent joins their outputs | DM §4.3, §5.2, AOL §2, Runtime §4.4 | Accepted, built |
| [0044](0044-running-a-contracts-criteria.md) | The quality engine runs a contract's criteria as its own principal: built-in deterministic evaluators bound by the deployment, and calibrated model evaluators at L2 | RQ §8 to §10, §17; Runtime §6.3, §8.6 | Accepted, built |
| [0045](0045-aopkg-package-format.md) | An .aopkg is a deterministic archive of the canonical CSM, its sources and a lock of content hashes; a host checks it, then runs it from the CSM | Charter §7.2, DM §2.5, §3.2, AOL §3.1, §11.1 | Accepted, built |
| [0046](0046-authenticating-api-callers.md) | API callers authenticate with bearer tokens from a configured OpenID Connect issuer; a registry of tenants, principals and grants decides what they may do | Charter §13, DM §11.1, §11.3, §11.6, Runtime §13.1 | Accepted, built |
| [0047](0047-reaction-dispatch-from-event-log.md) | Reactions are dispatched from the execution's ordered event log, once per event, as admitted application commands | AOL §8 (AOL-07), Runtime §5 (RT-03), DM §12.4 | Proposed |
| [0048](0048-transport-fallback-chain.md) | Transport fallback tries the next offering as a new admitted model call | Runtime §9.2, RQ §3.1, ADR-0026 | Accepted |
| [0049](0049-anthropic-messages-adapter.md) | Second inference adapter speaks Anthropic Messages | Runtime §9.2, RQ Q11 | Accepted |
| [0050](0050-durable-timers.md) | A timer is kernel state with a purpose; firing it is an admitted command, and a fired deadline fails its execution in one commit | Runtime §11 (RT-11), DM §13, AOL `wallTime` | Proposed |
| [0051](0051-delegate-command.md) | An agent delegates an open work item to a member of its collaboration space through an admitted `Delegate` command, bounded by its delegation depth and never widening authority | DM §4.3, §6.4, §13; Runtime §4.4; ADR-0037 item 4 | Accepted |
| [0052](0052-start-idempotency-returns-original-execution.md) | A repeated start key returns the original execution; event streams flush headers at once | Runtime admission; REST executions API | Accepted |
| [0054](0054-how-agent-os-is-distributed.md) | A website is the front door where people find and learn about Agent OS, with one route for every question and a pilot offer for sales; the software is distributed as an `aos` command for developers, a container image for self-hosted servers, and no download for a hosted service | Charter §12.3, §12.4; Runtime §12.1; MVP M6 | Proposed |
| [0055](0055-a2a-agent-gateway.md) | External agents are reached over A2A through an agent gateway, and each hand-over is an admitted `DelegateExternal` command, checked against the deployment's agents file, the recorded Agent Card hash and the money budget | Charter §10.5, §14.8; ADR-0051 open question 2 | Proposed |
| [0056](0056-approvals-and-questions-to-people.md) | A running execution can wait for a person: a command that needs approval is parked until a person with the role decides, and an agent may ask a person a question; both are kernel state with durable deadlines, and never approved by default | Runtime §4.1 stage 9, Q9; Domain Model §11.4 | Proposed |
| [0057](0057-streamed-model-output.md) | A client sees a model's answer as it is written, through a live side channel that is never journaled; readers opt in on the existing event stream | Runtime §9; Event API | Accepted; first slice built |
| [0058](0058-isolated-commands-and-workspace-files.md) | An agent runs declared commands and edits files in a per-execution workspace that starts as a copy and leaves as a patch, inside a closed container behind one sandbox port; every command and write is admitted and journaled | Runtime §8.6 (amends RT-10), §9.3; AOL autonomy | Proposed; security review accepted; slices 1 and 2 built |
| [0059](0059-open-core.md) | Agent4World stays open source under Apache-2.0; paid add-ons come later in their own private repository and plug into the core through its open extension points; safety is never a paid feature; outside contributions come under a contributor licence agreement; a signed Windows installer comes forward, and the first release doesn't wait for it | ADR-0054 Licence and §1 | Accepted |
| [0061](0061-dependency-policy.md) | A third-party NuGet package enters only through a pull request the owner approves; versions are exact, central and locked, and CI refuses a known vulnerability or a licence outside the allowed list, indirect packages included | ADR-0054 Licence; ADR-0017 | Accepted |
| [0063](0063-outcome-acceptance-and-repair.md) | An objective's outcome may carry a contract; the kernel completes the execution only when the latest version of the outcome has passed it, and a rejected outcome gets one bounded, recorded repair at a time while all other work is kept | AOL §4.5, §4.6; DM §5.1, §5.2, §10.3, §12.1, §13; Runtime §6.1, §6.3 | Accepted; points 1 to 9 and 14 built, and the kernel's side of 10 to 13 and 15 |
| [0064](0064-rules-and-approval-for-one-tool-call.md) | A rule can name one tool; an admitted tool call carries its arguments, a person approves that stored call, and it is marked before it is sent, so it is sent once; a tool rule that cannot be enforced stops the deployment | AOL §4.2; Runtime §9.3, §10.3; DM §11.4, §13; amends ADR-0039, ADR-0056 | Accepted; rules for one tool are built, approval of one call is not |
| [0065](0065-typed-results.md) | A step's final answer is checked against the type its capability declares; an answer that does not fit is asked for again at most twice, and only one that fits is published; a later step can read a single field; a provider's structured output is a help, never the check | AOL §4.6, §5.1, §5.3, §5.6; Runtime §8.4, §9.2; DM §7.4 | Accepted; the check is built, no run uses it yet |
| [0066](0066-generated-media.md) | A step that makes a picture, sound or video places one admitted order with a media service behind a port of its own; the highest price is reserved first, an order that may have been received is never repeated unnoticed, and the file is stored by its hash outside the database and published as a small record | AOL §4.2, §5.2; DM §7.4, §13; Runtime §9, §15.1 | Accepted; not built |
| [0067](0067-model-spend-per-assignment.md) | A model call reserves money against the caller's cap on that work item as well as against the application's budget | AOL autonomy; ADR-0007 | Proposed; implemented for review |
| [0068](0068-declared-attempts-limit.md) | An application declares how many times a model call may be tried with `attempts max N`; a policy may lower that limit and never raise it | AOL application and policy; CSM; Runtime model calls | Proposed; implemented for review |

### Deliberately not locked

| ID | Why it stays proposed | Next step |
|---|---|---|
| AOL-03 Kind keyword set | Depends on concrete syntax | Syntax usability study (AOL Q5) |
| AOL-10 Inferred dependencies | Sound, but should be validated against real applications | Confirm after MVP |
| AOL-11 Static invariant checks | Follows from locked decisions; list will grow | Maintained in the language reference |
| AOL-12 Specification tests | Scope of test kinds still settling | Confirm after MVP |
| RT-08 Control-plane independence | Cache age vs. revocation latency is a security trade-off | Security review (Runtime Q11) |
| RT-10 Isolation tiers | Isolation technology and tier rules need threat modeling | Security review |
| CX-12 Stable-first frames for prompt caching | Performance choice; should be confirmed against measured provider cache behaviour | Measure during MVP |
| CX-13 Crypto-shredding for erasure | Legal acceptability varies by jurisdiction | Legal and security review (Context OS Q5) |
| Exploration policy (Resource & Quality §5.4) | Rate, caps and benefit need measurement | After MVP (Resource & Quality Q3) |
| Reservation sizing at p90 (Resource & Quality §6.1) | Percentile should be tuned from real cost distributions | After MVP |
