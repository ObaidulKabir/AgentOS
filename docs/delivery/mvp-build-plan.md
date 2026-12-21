# Agent OS — MVP Build Plan

| Field | Value |
|---|---|
| Version | 0.1 (Draft) |
| Date | 28 November 2026 |
| Status | Draft for planning review |
| Inputs | [Charter §15.1](../architecture/00-charter.md), MVP subsets in [Domain Model §14.1](../architecture/01-domain-model.md), [AOL §13](../architecture/02-aol-language.md), [Runtime §16](../architecture/03-runtime.md), [Context OS §13](../architecture/04-context-os.md), [Resource & Quality §17](../architecture/05-resource-quality.md); [ADRs 0001–0036](../architecture/decisions/README.md) |

---

## 1. Goal

Build the smallest system that demonstrates the **operating-system abstraction** end to end (Charter §15.1): a declared AOL application runs with two collaborating agents, under admission, budgets, a quality gate and durable recovery, and is fully observable. The reference application is **Market Brief** (Domain Model §14, AOL §2).

The MVP is not a demo built around one application. Every MVP capability must be general: it must work for any application written in the MVP language subset.

## 2. MVP Definition of Done

The MVP is done when all twelve charter items are demonstrated by automated tests and a scripted demo, against a clean install of the local and single-region topologies.

| # | Charter MVP item | Demonstrated by |
|---|---|---|
| 1 | Declarative application definition | Market Brief compiles from AOL to CSM and `.aopkg`; `aos check`, `aos build` |
| 2 | Typed agent definitions | Researcher and Writer with capability conformance checked by the compiler |
| 3 | Objective and work management | Achievement objective; two work items; dependency inferred from data flow |
| 4 | At least two collaborating agents | Researcher and Writer in a `directed` space with conversation |
| 5 | Artifact-based information exchange | `ResearchFindings` and `Brief` versions passed as `Ref<A>` |
| 6 | Event-driven state transitions | Ordered execution event stream; reactions (`switch … to profile`, `notify`) |
| 7 | ModelLattice integration | Requirement-based model binding resolved through the adapter; allocation records projection versions |
| 8 | Basic resource and budget management | Reserve/commit budgets; soft threshold triggers profile switch; hard limit stops a call |
| 9 | At least one independent quality gate | `BriefAcceptance` with deterministic and L2 model criteria; revise remediation |
| 10 | Durable execution state and recovery | Fault-injection suite: host and kernel kills mid-run, no repeated calls, identical final state |
| 11 | External invocation through SDK or API | Execution started and awaited from the .NET client SDK and REST |
| 12 | Execution observability | Trace per execution; cost attribution; Explain API for an agent step |

Additionally, a **second application** that differs in structure (for example three agents, a different gate, a tool with external read effects) must run without any MVP code change. This is the check that the MVP is general.

## 3. Scope

### 3.1 In scope

The union of the MVP subsets in the five architecture documents. Summary:

| Area | In the MVP |
|---|---|
| Language | AOL subset (AOL §13); CEL evaluator (ADR-0035); CSM; `.aopkg`; CLI `check`, `fmt`, `test`, `build`, `run --local`; basic language server |
| Kernel | Leases and fencing, full admission except approval routing, transactional outbox, PostgreSQL event fabric, durable timers, idempotency |
| Agents | AEE supervisor with eight interfaces, standard reasoning loop, step journal, ephemeral execution model, T0 and T1 isolation (.NET extensions) |
| Gateways and resources | Inference gateway (≥ 2 provider adapters, fallback), tool gateway (MCP client, HTTP), ModelLattice adapter, two-stage selection, expected-cost optimizer, p50/p90 estimates, reserve/commit budgets, profile switching |
| Context | Full resolution pipeline with pushed-down authorization; PostgreSQL full-text and vector indexes; frames and manifests; per-step snapshots; working memory and conversation; ungated `write` promotion; invalidation flags |
| Quality | Contracts; deterministic and model evaluators; L1 and L2 independence; cheapest-first with short-circuit; remediation `revise`, `retry`, `escalate model`, `fail`; calibration from gold sets; evidence |
| Consumption | Runtime REST API, Event API streaming, .NET client SDK |
| Observability | OpenTelemetry tracing, cost attribution, Explain API v1, minimal read-only web console for executions and traces |

### 3.2 Out of scope for the MVP

Visual designer and Studio (beyond the read-only console); approvals and waivers; human evaluators and review pools; persistent, pooled and actor agents; traits and unions in AOL; maintenance, optimization and reactive objectives; planned decomposition; gated promotion and application or tenant knowledge; live and on-behalf-of-initiator knowledge sources; exploration; response caching; multi-region; federation; TypeScript and Python SDKs and extensions; micro-VM isolation; crypto-shredding; managed SaaS operations.

Each item stays in the architecture, so the MVP must not make it harder to add later.

## 4. Assumptions

| Assumption | Effect if wrong |
|---|---|
| A ModelLattice API (REST) that can search offerings by capability and return pricing and limits is available to the team by milestone M5 | M5 slips; a stub adapter keeps earlier milestones moving |
| Accounts with at least two model providers from different model families | L2 gates cannot be demonstrated |
| .NET (current LTS) for all components; PostgreSQL with a vector extension available in development and CI | Port implementations change |
| The team can run a cross-functional group covering compiler, distributed systems, and applied AI | Workstreams serialize; schedule extends |
| Effort figures below are **desk estimates** made before the spikes | They will be re-estimated after milestone M0 |

## 5. Codebase Structure

Aligned with the SDK package family (Charter §12.2). One repository for the MVP.

```
/src
  AgentOS.Abstractions      shared kernel types: IDs, envelopes, quantities
  AgentOS.Language          AOL parser, checker, CEL evaluator, CSM
  AgentOS.Compiler          validation, lowering, packaging (.aopkg)
  AgentOS.Cli               aos CLI
  AgentOS.LanguageServer    LSP
  AgentOS.Kernel            execution kernel, admission, leases, outbox, timers
  AgentOS.EventFabric       PostgreSQL-backed fabric, subscriptions, reaction dispatcher
  AgentOS.Runtime.Services  planner (MVP), scheduler, recovery manager, coordination broker
  AgentOS.Agent             AEE supervisor, interfaces, step journal, standard reasoning loop
  AgentOS.Agent.Sandbox     T1 extension host
  AgentOS.Gateways          inference gateway, tool gateway, provider adapters, MCP client
  AgentOS.Resources         capability resolution, allocation, estimates, budgets, ModelLattice adapter
  AgentOS.Context           context service, pipeline, indexes, memory
  AgentOS.Quality           quality engine, evaluators, remediation, calibration
  AgentOS.Api               REST and Event API
  AgentOS.Client            .NET client SDK
  AgentOS.Console           read-only web console
/tests
  unit, spec (AOL test declarations), conformance (CEL), fault-injection, security, golden-trace, load
/samples
  MarketBrief, SecondApp
/docs
```

Dependency rule: domain and kernel projects never reference gateways, providers or infrastructure directly; everything external goes through ports (ADR-0017).

## 6. Workstreams

| ID | Workstream | Scope | Desk estimate (engineer-weeks) |
|---|---|---|---|
| W0 | Foundations and spikes | Repo, CI, PostgreSQL migrations, coding standards, telemetry plumbing; **CEL spike** (ADR-0035); **durable execution spike and fault-injection harness** (ADR-0036) | 6–9 |
| W1 | Language and compiler | AOL MVP subset parser and checker, CEL evaluator and cost estimator, quantity and decimal extensions, static invariant checks, CSM and canonical JSON, `.aopkg` and lock, CLI, basic LSP, spec tests. **In progress, 2026-11-28:** lexer, parser, a semantic checker (type resolution, capability conformance, work-item dependency-cycle detection per AOL-10/11), and a first CSM lowering pass with canonical JSON output are real and tested (`src/AgentOS.Language`, 60 passing tests across `tests/AgentOS.Language.Tests` and `tests/AgentOS.ArchitectureTests`) — the AOL-owned CEL evaluator now exists too (`src/AgentOS.Language/Evaluation`, 34 more tests, 94 total, including the spike's own representative expression set re-run through our own parser and evaluator to confirm they agree with it) — `aos check`/`build`/`fmt` CLI commands, an unparser with tested text round-trip (ADR-0011: formatting is idempotent and preserves canonical CSM), and CSM expressions now lower to their canonical printed form (spelling-independent) — `contract` declarations (require/advise criteria, independence levels, remediate steps) parse, check (the accepted contract must exist, take the right argument count and be `for` the work item's output type — AOL §5.6), print and lower to the CSM, and `samples/MarketBrief` now carries its quality gate — `evaluator` declarations with contract criteria checked against them; agent `profile` sections; `on <event> where ... { commands }` reactions (switch/notify/activate/assign/cancel/suspend/resume/reoptimize/request revision) and `policy` blocks, checked for real references (profiles, agents, objectives, work items) — samples/MarketBrief's budget-triggered profile switch now checks and round-trips end to end — `test` declarations with `given`/`expect` and `fixture("path.json")`, run for real by `aos test` against the evaluator (honestly scoped: it executes refinements and plain CEL expressions against JSON fixtures, not calls to declared `evaluator`/`capability` names, which are external and this evaluator can't invoke) — `samples/MarketBrief` now has 3 real tests against 2 real fixture files, all passing, and its whole file (not a fragment) round-trips through `aos fmt` and re-checks clean — `trait` declarations, with autonomy-rule composition made real: traits/base-agent rules merge into an agent's effective autonomy with most-restrictive-wins (ADR-0005), and a profile that would widen a merged verdict is a checker error — `union` declarations and `match` expressions, with real exhaustiveness checking by arm case name against declared unions (not full type inference — honestly scoped and documented); match parses, checks, prints, round-trips and lowers to the CSM, but the evaluator cannot run it yet (a documented, tested gap, not a silent one) — `requires source X: Type` / `requires role X` environment bindings, which connect to a real cross-check: a contract's `request waiver from <role>` is now verified against roles the application actually declares (when any are declared at all — the check stays silent if the feature is unused), closing a gap from the reactions/policy round where that role was never validated against anything — the evaluator now runs match expressions too, closing that gap: a union value at runtime is a tagged map (a 'case' field naming the case, other fields by name — reusing the existing map type rather than a new runtime representation), with each arm's bindings looked up by name; samples/MarketBrief's union now has a real passing test exercising it, not just a static declaration — not yet: context sections, contract `calibrated`/`fallback`/`inconclusive`/`audit` clauses, canonical CEL checked-expressions in the CSM (still printed text), comment/trivia retention, real CEL comprehension nodes for macros (handled structurally at eval time instead — a stated gap, see the Evaluator's doc comment), stable rename-surviving declaration IDs (current IDs are deterministic from module+kind+name only), `.aopkg` packaging, LSP. **2026-11-29:** the `after x soft` dependency flag (AOL §4.6/§13) was a documented, tracked-but-discarded gap in the parser — it's now carried through to the AST (`WorkDependency.IsSoft`), the CSM (`CsmWorkItem.SoftDependsOn`, a subset of the always-hard `DependsOn`), and the unparser, with real parser/checker/lowering/round-trip tests, not just the ordering it already had as a plain `after`. Separately — and not part of this W1 continuation — a parallel effort on the `cursor/local-work-run` branch merged the M1 (walking-skeleton: admission pipeline, local work execution with recorded-provider journaling, PostgreSQL execution log, `aos run --local`, HTTP execution API) and M2 (dependency-ordered execution, agent-autonomy/policy/budget enforcement) milestones into `master`; verified at HEAD: solution builds clean and all 258 tests passed before today's additions. | 16–22 |
| W2 | Kernel and events | Execution kernel, leases with fencing, admission pipeline (stages 1–8 and 10), command and event envelopes, transactional outbox, PostgreSQL fabric, subscriptions, reaction dispatcher, timers, idempotency | 12–16 |
| W3 | Agent host and durability | AEE supervisor, eight interfaces, instance tokens, standard reasoning loop, step journal, recovery manager, T1 sandbox for .NET extensions, scheduler (single pool) | 14–20 |
| W4 | Gateways and resources | Inference gateway with two provider adapters and fallback, tool gateway with MCP and HTTP, ModelLattice adapter and projections, capability resolution, two-stage selection with evaluator plan, estimates, optimizer, reserve/commit budgets, adaptive profile switching | 14–18 |
| W5 | Context | Resolution pipeline, pushed-down authorization, full-text and vector indexes, frames and manifests, snapshot reads, working memory, conversation projection with model-written summaries of long threads, promotion via `write`, invalidation flags, extractive compression; optional: one indexed document-store source with `agent-only` access | 10–14 |
| W6 | Quality | Contracts and gates, deterministic and model evaluators, independence L1/L2, short-circuit, inconclusive handling, remediation, structured feedback, gold-set calibration, evidence store, cost-of-quality reporting | 8–12 |
| W7 | Consumption and observability | REST and Event API, .NET client SDK, OpenTelemetry tracing, cost attribution, Explain API v1, read-only console | 8–12 |
| W8 | Integration and hardening | Market Brief and second app, end-to-end suites, security tests, load baseline, install docs | 8–12 |
| | **Total** | | **96–135** |

For orientation only: with six engineers and normal overhead, this is roughly six to eight months. Replace with a real schedule after M0.

## 7. Milestones

Each milestone ends with a demonstration that runs from a clean checkout, and with its exit criteria automated in CI.

```mermaid
flowchart LR
    M0[M0 Foundations & spikes] --> M1[M1 Walking skeleton]
    M1 --> M2[M2 Governed collaboration]
    M1 --> M3[M3 Durability]
    M2 --> M4[M4 Context & quality]
    M3 --> M4
    M2 --> M5[M5 Intelligent resources]
    M4 --> M6[M6 MVP complete]
    M5 --> M6
```

### M0 — Foundations and spikes

| | |
|---|---|
| Workstreams | W0 |
| Deliverables | Repository, solution layout and CI (done — scaffolded 2026-11-28); migration framework (layout and convention done; runner is W2); telemetry plumbing (done — shared `ActivitySource`/`Meter` in `AgentOS.Abstractions`); **CEL spike report** (done, toy scale — see below); **durable execution spike** with a fault-injection harness against a toy journal (done, toy scale — see below) |
| Exit criteria | ADR-0035 spike criteria met (or the build-from-spec fallback chosen); ADR-0036 spike criteria met on the prototype; re-estimated plan approved |
| Gate | If either spike fails its revisit trigger, stop and decide before M1 |
| Status (2026-11-28) | Both spikes ran at **toy scale** and passed, with real findings along the way: the CEL spike found Celly and TELUS Cel both evaluate the representative subset correctly, well under the 50 µs latency target, and recommends running the real cel-spec conformance suite against Celly next (`spikes/cel-spike/SPIKE-FINDINGS.md`). The durable-execution spike's fault-injection harness caught and fixed a real duplicate-external-call bug, then passed 10/10 scenarios (`spikes/durable-execution-spike/SPIKE-FINDINGS.md`). Neither is the full-scale version this milestone ultimately needs: the CEL spike hasn't run the official conformance suite, and the durable-execution spike is one process against a toy schema, not the real multi-node kernel. Architecture boundary tests (`tests/AgentOS.ArchitectureTests`) and CI are in place and green. Re-estimation of W1–W8 against real numbers is still outstanding. |

### M1 — Walking skeleton

The thinnest end-to-end path through every layer.

| | |
|---|---|
| Workstreams | W1, W2, W3, W4, W7 (thin slices) |
| Deliverables | AOL subset for one agent, one capability, one achievement objective, one declared work item; compile to CSM; deploy locally; `StartExecution` via REST; kernel processes commands with admission stages 1–5; one agent instance runs the standard loop; one model call through the inference gateway with a **pinned** offering; artifact published; events persisted and streamed; trace visible |
| Exit criteria | A one-agent "summarize this text" application runs end to end from `aos run --local`; every state change in the trace is an admitted command with an event |

### M2 — Governed collaboration

| | |
|---|---|
| Workstreams | W1, W2, W3, W4 (selection core) |
| Deliverables | Two agents in a `directed` space; data-flow dependencies; agent-proposed work splits within autonomy limits (planner limited to declared work and proposed splits); full admission stages 1–8 (permission, autonomy, policy, budget); default-deny autonomy; reserve/commit budgets on the execution tree; artifacts as `Ref<A>`; reactions; tool gateway with an MCP tool and an HTTP tool; T1 sandbox for a .NET extension evaluator; **two-stage selection** (ADR-0026) over offerings configured statically in the environment through the stub ModelLattice adapter, including the evaluator plan |
| Exit criteria | Market Brief runs without a quality gate; tests show rejected commands for autonomy, policy and budget violations with recorded reasons; a reaction switches a profile at a soft threshold; an infeasible allocation produces `Allocation.Infeasible` with reasons |

### M3 — Durability

Can run in parallel with M2 after M1.

| | |
|---|---|
| Workstreams | W2, W3 |
| Deliverables | Production step journal; recovery manager; kernel failover by lease; checkpoints; durable timers; unknown-outcome reconciliation; fault-injection suite in CI |
| Exit criteria | The ADR-0036 exit criteria hold against the real implementation for Market Brief: kills at every boundary, no repeated recorded calls, no duplicate commands, identical final state |

### M4 — Context and quality

| | |
|---|---|
| Workstreams | W5, W6 |
| Deliverables | Context pipeline with pushed-down authorization; frames, manifests and snapshots; working memory and conversation; ungated promotion; invalidation flags; quality engine with `BriefAcceptance`; L2 evaluator selection through the evaluator plan; short-circuit; revise remediation with feedback as untrusted data; gold-set calibration; evidence |
| Exit criteria | Market Brief runs **with** its gate; a seeded bad brief fails, is revised and passes; evaluator frames provably exclude producer memory; security tests show no unauthorized entry is ever retrieved or counted |

### M5 — Intelligent resources

| | |
|---|---|
| Workstreams | W4 |
| Deliverables | Real ModelLattice adapter and projections replacing the stub; requirement-based model bindings; candidate sets computed at deployment from ModelLattice; estimates with priors and shrinkage; expected cost of accepted outcome; lexicographic objective; `success >=` constraint with lower confidence bound; adaptive switching with hysteresis |
| Exit criteria | Allocation records explain every choice; a scripted test reproduces the Resource & Quality §18 example (the cheaper-per-call offering loses on expected cost) |

### M6 — MVP complete

| | |
|---|---|
| Workstreams | W7, W8 |
| Deliverables | .NET client SDK; Event API streaming; Explain API v1; cost attribution; read-only console; second application; install guide for local and single-region; load baseline. Proposed by [ADR-0054](../architecture/decisions/0054-how-agent-os-is-distributed.md), if accepted: a release workflow publishing the `aos` .NET tool, self-contained programs and the server image; question routing and `SECURITY.md`; a first website; discovery questions and a pilot offer |
| Exit criteria | All twelve Definition-of-Done items (§2) pass in CI and in the scripted demo; the second application runs without MVP code changes |

## 8. Test Strategy

| Layer | What it proves | Tooling |
|---|---|---|
| Unit | Component logic | Standard .NET test framework |
| AOL spec tests | Contracts, policies and structure of sample apps (AOL §12.3) | `aos test` |
| CEL conformance | Expression semantics match CEL | CEL conformance suite in CI (ADR-0035) |
| Property-based invariants | Admission never applies a command that violates permission, autonomy, policy or budget; budgets never go negative; delegation never widens authority | Property-based testing over generated command sequences |
| Fault injection | Recovery correctness (ADR-0014, ADR-0036) | Harness from M0, extended at M3 |
| Security | Pushed-down authorization (ADR-0019), untrusted-data marking (ADR-0013), no secrets in events, journals or frames (ADR-0015), tenant isolation | Dedicated suite; red-team prompts against the reasoning loop |
| Golden traces | Event sequences of sample apps stay stable across changes (with recorded model responses) | Recorded providers in `run --local` |
| Load baseline | Kernel command latency, journal write latency, admission p99, context resolution p95 | Load scripts in M6 |

Model calls in automated tests use **recorded providers** by default; a smaller nightly suite runs against real providers.

## 9. Decisions and Inputs Needed

| Needed by | Decision or input | Owner |
|---|---|---|
| M0 | Team composition and dates for the re-estimated schedule | Project owner |
| M0 | Model provider accounts (≥ 2 model families) | Project owner |
| M1 | AOL concrete syntax study for the MVP subset (AOL Q5); freeze MVP syntax | Language lead |
| M2 | Security review of T1 sandbox design (RT-10) for .NET extensions | Security |
| M2 | FlowOS reuse evaluation for any port (ADR-0017 process) | Architecture |
| M5 | ModelLattice API availability and contract | ModelLattice team |
| M6 | Install targets for self-hosted (supported PostgreSQL versions and managed services) | Platform |

## 10. Risks

| Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|
| Durable journal proves harder than estimated | Medium | High | M0 spike with fault-injection harness; revisit trigger in ADR-0036 |
| CEL evaluator, cost estimator and extensions take longer | Medium | Medium | M0 spike; start from a conformant community library if one qualifies |
| ModelLattice API not ready | Medium | Medium | Stub adapter with static projections until M5 |
| Admission latency too high with full policy bundles | Low | High | Benchmarks from M2; compiled policy bundles; cost-bounded expressions |
| L2 evaluators too weak on gold sets | Medium | Medium | Composite evaluators; tune rubrics; deterministic criteria first |
| Scope creep toward a demo-specific system | Medium | High | Second application required for MVP exit; architecture review at each milestone |
| Prompt-injection weaknesses in the reasoning loop | Medium | High | Security suite from M4; untrusted-data marking enforced in the frame assembler |
| PostgreSQL becomes a bottleneck early | Low | Medium | Load baseline at M6; partitioning plan ready; ports allow change |

## 11. First Two Weeks

1. ~~Set up the repository, solution layout (§5), CI, migrations and telemetry plumbing.~~ Done 2026-11-28.
2. ~~CEL spike: prototype against Celly, Cel.Core family and TELUS Cel; benchmark admission-style evaluation.~~ Done at toy scale 2026-11-28 (`spikes/cel-spike`). **Remaining:** run the official cel-spec conformance suite against Celly; prototype the decimal and quantity extensions.
3. ~~Durable execution spike: prototype the step journal schema and supervisor journaling; build the fault-injection harness and run it against a scripted agent.~~ Done at toy scale 2026-11-28 (`spikes/durable-execution-spike`), including catching and fixing a real duplicate-effect bug. **Remaining:** repeat at real scale once W2/W3 build the actual kernel, outbox and step journal; add concurrent-writer and throughput scenarios.
4. Write the AOL MVP subset grammar and start the syntax study with two or three target developers.
5. Request ModelLattice API access and model provider accounts.

## 12. Design Review — 30 November 2026

A review of the M1/M2 runtime and its seam with the language, against the locked ADRs. Each fix below started as a failing test.

**Fixed**

| # | Problem | Fix |
|---|---|---|
| 1 | `aos run` kept only the first word of an autonomy or policy action, so `allow call WebSearch` became `allow call` — a widening that ADR-0005 forbids | A qualified or conditional allow is not installed; a deny cut to its key only gets stricter, so it stays |
| 2 | The model received the role as CEL source text, quotes and escapes included (`'Don\'t guess.\nCite sources.'`) | `DeclaredWork` evaluates the role expression |
| 3 | A stale expected revision was remembered under the idempotency key, so recovery's same-key re-issue (Runtime §10) could never succeed, and each stale attempt appended an event | A stale revision writes nothing and returns the current state, as an apply-time conflict already did |
| 4 | Command ids repeated across work items, so an event's causation id did not identify one command | Ids include the work item |
| 5 | Inputs were matched to dependencies by substring (`regather.output` received `gather`'s artifact) | Whole identifiers, through the AOL lexer |
| 6 | Declared budget caps other than model calls were silently ignored by `run --local` | Each one is reported as a warning |

**Added**

- **Execution completion.** `CompleteExecution` → `Execution.Completed` and a terminal `Completed` phase (Domain Model §12.1), admitted only when no step or model call is open. The SSE stream closes after a terminal event, so a caller can await an execution.
- **Execution failure.** `FailExecution` → `Execution.Failed` and a terminal `Failed` phase (Domain Model §12.1, Active → Failed). The runner fails an execution when governance (authentication, permission, autonomy, policy or budget) refuses any of its work items: that decision is remembered under its key, so the execution could never finish and used to stay running forever. The event names the work item, stage and rule. A failed model call does not fail the execution, so a later run resumes it. A run against a finished execution sends no commands.
- **REST executions run under the application's governance.** `Deployment` compiles an application's plan and its autonomy, policy and budget into the admission catalog, once, for every host: `aos run --local` and the API now share it instead of the CLI owning it. With `AGENTOS_APP` set, the API hosts that application: a started execution runs in a background worker (at most one run per execution, eight at a time, cancelled and awaited on shutdown), a start of any other application is refused before anything is written, and repeating the start of a stalled execution resumes it by re-sending the caller's own start command, which the kernel deduplicates. Toward MVP item 11.
- **The execution keeps its input.** `StartExecution` carries the input, which is stored with the execution (Domain Model §12.1) and in `Execution.Started`; migration `0004` adds the column, applied on open. Every run, including a resume, uses the stored input rather than the one it was handed, so an execution never mixes two inputs, and a repeated start cannot change it.
- **Async I/O end to end.** The store port, admission, the inference gateway, the agent loop, the REST API and the CLI are asynchronous and cancellable; the PostgreSQL store uses Npgsql's async API.
- **Parallel work.** `RunPlanAsync` starts each work item as soon as the items it depends on have published, so independent items run concurrently. A command that loses a revision race is re-sent at the current revision by `CommandSender`; admission re-checks every work-item rule on each attempt, so retries cannot duplicate an effect, and tests show the model-call budget cannot be overspent under contention. `aos test` evaluates test declarations in parallel and reports them in declaration order.

**Open gaps (not fixed here)**

| Gap | Why it matters |
|---|---|
| A host serves one application, and the admission catalog is global per pipeline, not scoped per deployment | Two applications on one host would share policy |
| Model calls in hosts use recorded responses only | MVP items 7 and 8 need the inference gateway's provider adapters (W4). Tracked: [Runtime §16](../architecture/03-runtime.md), [Resource & Quality §19 Q11](../architecture/05-resource-quality.md); DevWeave `AOS-ARCH-PROVIDER-ADAPTER`. First adapter implemented by `AOS-W-PROVIDER-ADAPTER`: OpenAI-compatible, opt-in with `--providers` or `AGENTOS_PROVIDERS` (Runtime §9.2). Still missing: a second adapter, fallback, and metering |
| The action vocabulary (`call`, `publish`, `step`) is the kernel's; AOL's own actions (`spend`, `delegate`, `message`, `split`, `tools`) have no mapping | Most declared autonomy is not enforceable yet; needs an ADR. Resolved: [ADR-0037](../architecture/decisions/0037-autonomy-action-vocabulary-mapping.md) (RT-14, Proposed); DevWeave `AOS-ADR-ACTION-VOCAB`. Implemented by `AOS-W-ACTION-VOCAB`: one admission key per command, the mapping table in `AutonomyActions`, and a deployment warning for every rule not yet enforced. The verbs it marks as not enforced still need their admitted commands |
| Only the model-call count is budgeted; no money, tokens or time, and no reserve/commit | MVP item 8 |
| A model call that keeps failing leaves the execution running with an open step; nothing gives up after a limit | Needs a retry budget and timers (M3) before such an execution is failed automatically. Tracked: [Runtime §11, §17 Q13](../architecture/03-runtime.md); DevWeave `AOS-REQ-RETRY-LIMIT`. Implemented by `AOS-W-RETRY-LIMIT` without timers, since retries only happen on resume: failed attempts are journaled, and the third fails the execution. Still open: back-off for automatic retries (needs timers), and declaring the limit in AOL |
| PostgreSQL commits serialize on the lease row | Correct for one node, and tenant-rejection sequencing relies on it; revisit with multi-node leases |
| The SSE stream polls the store every 20 ms | Should be fed by the outbox and event fabric (W2) |
| A work item gets one text input; a capability with several arguments sees only the first dependency's artifact | Data flow beyond chains is lossy |
| `after x soft` is recorded in the CSM but scheduled as a hard dependency | Scheduler does not use the flag yet |
| Migration 0002 was edited after release; 0003 is a compatibility shim | Migrations should be append-only |

## 13. Traceability

| Source | Covered by |
|---|---|
| Charter §15.1 MVP items 1–12 | §2 |
| Domain Model §14.1 MVP subset | §3.1, M1–M4 |
| AOL §13 Language MVP subset | W1, M1–M2 |
| Runtime §16 Runtime MVP subset | W2, W3, M1–M3 |
| Context OS §13 MVP subset | W5, M4 |
| Resource & Quality §17 MVP subset | W4, W6, M4–M5 |
| ADR-0035 validation spike | M0 |
| ADR-0036 validation spike | M0, M3 |

## 14. Status and Next Plan — 6 December 2026

**Verified status** (clean build, full test run, this date):

| | |
|---|---|
| Build | Clean, 0 errors, 0 warnings |
| Tests | 287 passing — 4 `AgentOS.ArchitectureTests`, 40 `AgentOS.Kernel.Tests`, 186 `AgentOS.Language.Tests`, 21 `AgentOS.Cli.Tests`, 19 `AgentOS.Runtime.Services.Tests`, 17 `AgentOS.Api.Tests`. 9 `AgentOS.Persistence.Tests` fail only for lack of a running local PostgreSQL (environmental — bring up `infra/`'s compose first; not a defect) |
| Branch | `cursor/local-work-run` carries no commits of its own beyond `master` (already merged via PR #5) but is 6 commits behind it, missing PR #6's `AgentOS.DevWeave` worker adapter. It still holds uncommitted work: the execution-input-persistence change (22 files, migration `0004`) and this week's doc updates (ADR-0037 and its cross-references) — both pass the test run above |
| §6 W1 row | The "94 total" language-test figure dated 2026-11-28 is stale against the 186 verified above; `git log` shows no W1 commits after the 2026-11-29 note, so the growth is real work not yet narrated here, not a miscount — needs the person who made each addition to write the catch-up note rather than a guess |

**DevWeave plan status:** 4 Knowledge items Accepted (`AOS-ADR-ACTION-VOCAB`, `AOS-ARCH-PROVIDER-ADAPTER`, `AOS-REQ-RETRY-LIMIT`, `AOS-ARCH-STEP-JOURNAL`); work-item proposals for all four (`AOS-W-ACTION-VOCAB`, `AOS-W-PROVIDER-ADAPTER`, `AOS-W-RETRY-LIMIT`, `AOS-W-STEP-JOURNAL`) filed today, each waiting for a person to create it on the Work page before `claim_next_ready_work_item` can hand it out. 22 Knowledge items remain Proposed (M3–M6 deliverables and a W1 backfill); 5 Rejected. The 5 existing Work items are all M1/M2 and already reported Completed.

**Next plan, in order:**

1. Commit the uncommitted Phase 6 and doc changes — tests pass; nothing blocks this.
2. Sync `cursor/local-work-run` with `master` (brings in the DevWeave worker adapter from PR #6).
3. On DevWeave: accept the 4 pending work-item proposals so there is a real claimable backlog.
4. Build `AOS-W-ACTION-VOCAB` first — ADR-0037's fix is small and fully specified, and it closes a real bug (the `call` key collision). Then `AOS-W-STEP-JOURNAL`, M3's first accepted deliverable.
5. Reconcile the stale W1 test-count note above.
6. Continue DevWeave review of the remaining 22 proposals; answer new reviewer questions as they appear (agent guide C4b).

## 15. Distribution, Website and First Customers — 21 December 2026

The plan said how Agent OS is built, not how anyone gets it or hears of it. [ADR-0054](../architecture/decisions/0054-how-agent-os-is-distributed.md) (Proposed) answers both, after a review from sales, marketing, deployment, client questions and discovery:

- **Find:** a static website for one first target customer, with documentation generated from `docs/`, a Pilot page and a contact route for each kind of question.
- **Get:** the `aos` command as a .NET tool and as self-contained programs, a server container image, and no download for a hosted service, all from one tagged and verified release.
- **Buy:** discovery questions that choose the deployment, and a fixed pilot judged by criteria written before it starts.

It is filed in DevWeave as AOS-ADR-0054-DISTRIBUTION-AND-WEBSITE, with requirements AOS-REQ-RELEASE-CHANNELS, AOS-REQ-WEBSITE-FIRST-RELEASE, AOS-REQ-QUESTION-ROUTING and AOS-REQ-SALES-PILOT-KIT, and builds on the approved AOS-REQ-SINGLE-MACHINE-TOPOLOGY (container image, Compose, HTTPS, health endpoints, runbook), which has no work item yet.

**Licence:** answered on 2026-12-22. Agent OS is licensed under Apache-2.0 (`LICENSE`, `NOTICE`; AOS-Q-LICENCE). **Still open, and blocking the website:** the public name, domain, first target customer and message (AOS-Q-NAME-DOMAIN-POSITIONING), the owner's to answer.
