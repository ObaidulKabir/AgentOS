# Agent OS — AOL Language Architecture

| Field | Value |
|---|---|
| Version | 0.4 (Draft; core decisions locked) |
| Date | 28 November 2026 |
| Status | Draft for architecture review |
| Baseline | [Charter v1.0](00-charter.md), [Domain Model v0.1](01-domain-model.md) |
| Roadmap phase | Phase 2 — Programming Language (feeds Phase 3 — Compiler and Toolchain) |
| Resolves (proposed) | Charter §17 "AOL"; Domain Model Q12 |

---

## 0. How to Read This Document

### 0.1 Purpose

This document defines the architecture of **AOL (Agent Operating Language)**, the provisional name of the language for writing Agent Applications (Charter §6). It covers what the language is for, how programs are structured, the type system, expressions, reactive rules, imperative extensions, the canonical specification model and the compiler pipeline.

It is an **architecture** document, not the language reference. For what the compiler accepts today, the [AOL language reference](../language/aol-reference.md) gives the full grammar, every keyword and every error code. The standard library reference and the formal semantics come later, as separate specifications, once the decisions here are reviewed. All syntax shown is a **proposal** meant to make the decisions concrete; it is not frozen.

### 0.2 Status markers

Same convention as the domain model: **[LOCKED]** restates a charter decision, **[LOCKED — ADR-NNNN]** is locked by that ADR (section detail beyond the ADR's decision text stays proposed), **[PROPOSED]** is introduced here, **[OPEN]** is deliberately undecided and listed in §14.

### 0.3 Constraints inherited from the charter [LOCKED]

| Charter | Constraint |
|---|---|
| §3, §6.1 | AOL is a strongly typed, object-oriented, declarative language |
| §3, §6.2 | Hybrid model: declarative definitions plus imperative extensions |
| §6.1 | Composition and explicit contracts are preferred over deep inheritance |
| §6.1 | Supports interfaces/contracts, constraints and policies, reactive event declarations, runtime bindings, versioning |
| §6.3 | Code, visual designer and programmatic APIs share one **canonical specification representation** |
| §6.3 | YAML/JSON may be serialization formats but do not define the abstraction |
| §8.1 | Events and commands are distinct |
| §8.3 | Declarative event subscriptions and reactive policies (`on … where … { … }`) |

### 0.4 Language decisions (summary)

| ID | Decision | Section | Status |
|---|---|---|---|
| AOL-01 | AOL is a **specification language**, not a general-purpose one: its core is total, pure and side-effect free | §1.2 | LOCKED — [ADR-0010](decisions/0010-aol-total-specification-language.md) |
| AOL-02 | Every AOL declaration compiles to exactly one domain-model definition object | §4 | LOCKED — [ADR-0011](decisions/0011-canonical-specification-model.md) |
| AOL-03 | A small fixed set of **kind keywords** for concepts the compiler must understand; everything else is standard-library types | §4.1 | Proposed (depends on syntax study, Q5) |
| AOL-04 | Nominal type system with refinements, units of measure, no null and no user-level subtyping of records | §5 | LOCKED — [ADR-0012](decisions/0012-aol-nominal-type-system.md) |
| AOL-05 | Expressions use CEL semantics and CEL's checked AST, with an Agent OS–owned .NET evaluator | §6 | LOCKED — [ADR-0035](decisions/0035-expression-language-cel.md) |
| AOL-06 | Natural-language instructions are typed values; runtime data interpolated into them is marked as untrusted | §7 | LOCKED — [ADR-0013](decisions/0013-typed-instructions-and-untrusted-data.md) |
| AOL-07 | Reaction bodies may only issue commands, which go through admission like any other command | §8 | LOCKED — [ADR-0004](decisions/0004-admission-of-all-state-changes.md) |
| AOL-08 | Imperative logic lives in host languages (.NET first) behind AOL-declared signatures, with generated typed bindings | §9 | LOCKED — [ADR-0010](decisions/0010-aol-total-specification-language.md) |
| AOL-09 | The **Canonical Specification Model (CSM)** is the source of truth; text and visual forms round-trip through it | §10 | LOCKED — [ADR-0011](decisions/0011-canonical-specification-model.md) |
| AOL-10 | Work dependencies are inferred from data flow, with explicit ordering only where data flow does not imply it | §4.6 | Proposed |
| AOL-11 | Domain invariants are checked at compile time wherever they can be decided statically | §11.3 | Proposed |
| AOL-12 | Specification tests are part of the language (`test` declarations) | §12.3 | Proposed |

### 0.5 Revision history

| Version | Changes |
|---|---|
| 0.1 | Initial draft |
| 0.4 | AOL-05 locked (ADR-0035); expressions use CEL names (`size` replaces `count`/`length`) |
| 0.3 | AOL-01, 02, 04, 06, 07, 08, 09 locked (ADR-0004, ADR-0010 to ADR-0013); instructions may be loaded from package files (`role from "…"`) |
| 0.2 | Review fixes: waiver moved into remediation (a `Failed` work item is terminal, Domain Model §5.2); reaction ordering made consistent with order-independent declarations; artifact values passed as `Ref<A>`; work names in expressions denote templates; profile `model` merge rule; refined types and aliases; `Template(…)` uses named parameters instead of an anonymous record; model-based evaluator declaration form; `requires role`; idempotency keys include statement position |

---

## 1. Design Goals and Non-Goals

### 1.1 Goals [PROPOSED]

1. **Intent, not orchestration.** A developer states objectives, agents, contracts and policies; the OS decides execution strategy (P1, P3).
2. **Analyzable before running.** The compiler, the planner, policy engines and the visual designer must be able to read and reason about a specification without executing it.
3. **Governance is visible in the source.** Autonomy limits, budgets, quality gates and permissions are written in the same file as the agents they govern, not hidden in configuration.
4. **Readable by non-specialists.** Product owners and reviewers should be able to read an application definition and understand what it is allowed to do.
5. **Safe by construction.** Default-deny autonomy, no secrets as values, no direct state mutation and typed boundaries around natural language.
6. **One model, many editors.** Text, visual designer and APIs are equal views of the same specification.
7. **Stable over time.** Editions and compatibility checks let applications written today keep compiling.

### 1.2 Non-goals (AOL-01) [LOCKED — ADR-0010]

AOL is **not** a general-purpose programming language. It has no unbounded loops, no recursion, no mutable variables, no I/O and no exceptions. Any computation that needs those belongs in an imperative extension (§9).

This is a deliberate trade. Keeping the declarative core total (every expression terminates) and pure (no side effects) is what lets the OS:

- validate applications statically (§11.3),
- evaluate guards and policies inside admission safely and quickly,
- let the planner and optimizer reason about specifications,
- give the visual designer a model it can fully represent.

AOL is also not a prompt templating language and not a workflow language. Prompts are one kind of value in it (§7), and sequencing is something the OS derives, not something the developer writes step by step.

---

## 2. AOL at a Glance

The domain model's MVP example (Domain Model §14), written in AOL. The artifact type is called `Brief` here so that it does not clash with the application's name.

```aol
/// Two agents research a topic and write a cited market brief.
module acme.research.brief

import std.tools.web.Search
import std.quality.CitationCoverage
import std.quality.model.Consistency

// ---------- Data ----------

type Claim {
  id: Id
  statement: Text
  sources: List<Url> where size(sources) >= 1
  confidence: Score
}

artifact ResearchFindings {
  topic: Text
  claims: List<Claim> where size(claims) in 3..50
}

type Citation {
  claimId: Id
  url: Url
}

type Section {
  heading: Text where size(heading) <= 80
  body: Text
  citations: List<Citation>
}

artifact Brief {
  title: Text where size(title) <= 120
  sections: List<Section> where size(sections) >= 1
}

// ---------- Capabilities ----------

capability GatherFindings(topic: Text) -> ResearchFindings {
  effects read.external
}

capability ComposeBrief(findings: ResearchFindings) -> Brief {
  effects none
}

// ---------- Agents ----------

agent Researcher {
  role """
    You research a market topic and record specific, verifiable claims.
    Every claim must cite at least one source URL.
    """
  provides GatherFindings
  uses Search

  model {
    require toolUse
    require contextWindow >= 128k tokens
    prefer lowerCost
  }

  autonomy {
    allow split depth <= 1
    allow tools with effects read.*
    allow spend <= 2 USD per assignment
    deny delegate
  }
}

agent Writer {
  role """
    You write a concise market brief from research findings.
    Cite the claim behind every factual sentence.
    """
  provides ComposeBrief

  model {
    require contextWindow >= 200k tokens
    require tier >= advanced
  }

  profile fast {
    model { require tier >= standard; prefer lowerCost }
  }

  autonomy {
    allow message Researcher
    allow spend <= 3 USD per assignment
  }
}

// ---------- Quality ----------

evaluator Readability(subject: Brief) -> Score
  implemented by dotnet "Acme.Research.Quality.ReadabilityEvaluator"
  effects none

contract BriefAcceptance(findings: ResearchFindings) for Brief {
  require CitationCoverage(subject, findings) == 1.0
  require Consistency(subject, findings) >= 0.8
    independent by modelFamily
  advise Readability(subject) >= 0.6

  remediate {
    revise max 2
    escalate model max 1
    request waiver from editor
    fail
  }
}

// ---------- Application ----------

application MarketBrief {
  input topic: Text
  input deadline: Duration = 30 min
  output brief: Brief

  config region: Region = EU
  requires role editor

  budget {
    money <= 10 USD
    wallTime <= deadline
    warn at 80%
  }

  space Team directed {
    members Researcher, Writer
  }

  objective ProduceBrief achievement {
    work gather  = GatherFindings(topic) by Researcher
    work compose = ComposeBrief(gather.output) by Writer
      accept BriefAcceptance(gather.output)
    outcome brief = compose.output
  }

  on Budget.ThresholdReached where event.scope == execution {
    switch Writer to profile fast
  }

  on WorkItem.Failed where event.workItem.template == compose {
    notify initiator
  }

  policy residency {
    deny allocate where provider.region != config.region
  }
}

test "a brief with an uncited claim is rejected" {
  given findings = fixture<ResearchFindings>("findings/basic.json")
  given brief    = fixture<Brief>("briefs/uncited.json")
  expect BriefAcceptance(findings) on brief fails require CitationCoverage
}
```

What the example shows:

- Nothing says "call the researcher, then call the writer". `compose` depends on `gather` because it consumes `gather.output` (AOL-10).
- The quality gate, its independence requirement and its remediation are part of the specification, not runtime code. If revision and model escalation both fail, the editor is asked for a waiver before the work item fails; once it has failed, nothing can revive it.
- Autonomy is default-deny: Writer may message Researcher and spend money, and can do nothing else that requires permission.
- One evaluator is imperative (C#), declared with a typed AOL signature.
- The reactions only issue commands (`switch`, `notify`); they do not change state themselves.

---

## 3. Program Structure

### 3.1 Packages, modules and manifest [PROPOSED]

- A **package** is the unit of versioning and distribution and becomes an `.aopkg` (Charter §7.2). Its manifest `package.aol` declares the package name, version, language edition, dependencies and extension projects.
- A **module** is one `.aol` file with a `module` header. Declarations in a module are **order-independent**.
- A package's dependencies are resolved into `package.lock`, which pins exact versions and content hashes. Builds use only the lock (Domain Model §2.5).

```aol
package acme.research
version 0.1.0
edition 2027

depends std            ^1.0
depends acme.quality   ^2.3

extensions dotnet "src/Acme.Research.Extensions.csproj"
```

### 3.2 Names, imports and visibility [PROPOSED]

- Fully qualified names follow the package/module path: `acme.research.brief.Researcher`. The published qualified name of a definition adds the version: `acme.research/Researcher@0.1.0`.
- `import` brings names into scope; aliases are allowed (`import acme.quality.Tone as BrandTone`).
- Declarations are **package-internal by default**; `public` exports them to other packages. Only public declarations count toward a package's compatibility surface (§3.4).

### 3.3 Lexical conventions [PROPOSED]

- UTF-8 source. `//` line comments, `/* */` block comments, `///` documentation comments that are kept in the CSM and shown in Studio.
- Declaration and type names use `PascalCase`; fields, parameters and work names use `camelCase`.
- Triple-quoted strings (`"""…"""`) strip common indentation and are used for instructions.
- Quantity literals carry units: `30 min`, `2 USD`, `128k tokens`, `80%`.

### 3.4 Editions and compatibility [PROPOSED]

- The manifest declares a language **edition** (e.g. `2027`). New editions may change syntax or defaults; the compiler supports older editions, and packages of different editions can depend on each other because they meet at the CSM level.
- The compiler checks semantic versioning on publish: removing a public declaration, changing a capability's input/output types incompatibly or narrowing an artifact type's accepted values requires a major version bump. Compatibility rules for artifact schema evolution are [OPEN] (§14, Q6).

---

## 4. Declarations

### 4.1 Kind keywords and the domain model (AOL-02 [LOCKED — ADR-0011], AOL-03 [PROPOSED])

Each top-level declaration produces one definition-layer object from the domain model. Concepts whose semantics the compiler must check get a keyword; parameterizable but semantically ordinary concepts are standard-library types.

| Keyword | Produces (Domain Model) | Notes |
|---|---|---|
| `application` | `ApplicationVersion` (§3.2) | One per package entry point; a package may contain libraries with no application |
| `type`, `enum`, `union` | Data types | Plain data; not domain objects on their own |
| `artifact` | `ArtifactType` (§7.4) | A record type that is also an exchangeable, versioned artifact |
| `capability` | `Capability` (§4.4) | Typed signature plus effects |
| `agent` | `AgentDefinition` (§4.1) | Includes `profile`, `autonomy`, `model`, `context` sections |
| `trait` | Reusable agent fragment | Composed into agents (§4.3) |
| `objective` | `ObjectiveDefinition` (§5.1) | Declared inside an application, or as a reusable public objective |
| `work` | Declared `WorkItem` template (§5.2) | Inside objectives |
| `space` | `CollaborationSpaceDefinition` (§6.1) | |
| `context` | `ContextSpaceDefinition` + `ContextPolicy` (§7) | |
| `contract` | `QualityContract` (§10.1) | Parameterizable |
| `evaluator` | `Evaluator` (§10.2) | Standard, model-based or extension-backed |
| `policy` | `Policy` (§11.2) | |
| `on` | Reaction (application `reactions`, §3.2) | |
| `extension` | Extension entry point | Generic form of `implemented by` |
| `test` | Specification test | Not part of the deployed package (§12.3) |

Budgets, optimization profiles, SLOs, constraints and remediation policies are written as **sections** inside the declarations above (`budget { … }`, `optimize { … }`, `remediate { … }`); they are standard-library types with dedicated syntax, not top-level kinds.

### 4.2 `agent` [PROPOSED]

| Section | Maps to | Content |
|---|---|---|
| `role` | `role` | An `Instruction` (§7) |
| `provides` | `provides` | Capabilities this agent implements; the compiler checks the agent can produce the capability's output type |
| `uses` | `requires` | Capabilities it needs (tools, other agents' capabilities) |
| `model { … }` | `ModelBinding` | `require` (hard), `prefer` (soft), or `pin` a specific offering; fallback and escalation rules |
| `autonomy { … }` | `AutonomyBoundary` | `allow`, `require approval`, `deny` rules; unlisted means deny |
| `context { … }` | `contextNeeds` | `ContextView` declarations: what it reads, size budget, freshness |
| `profile Name { … }` | `AgentProfile` | Overrides individual `model` requirements (a restated requirement replaces the base one; the rest are inherited) and may tighten `autonomy`; widening autonomy is a compile error. Switching to a profile at runtime is still subject to the quality-first rule (Domain Model §9.4) |
| `execution` | `executionModel`, `concurrency` | `ephemeral` (default), `persistent`, `pooled`, … |
| `behavior` | `behavior` | Optional imperative extension that replaces or wraps the default reasoning loop |

Without `behavior`, the agent runs the OS's standard reasoning loop driven by its role, resolved context and capabilities. Most agents should not need `behavior`.

Every `autonomy`/`policy` verb (`spend`, `delegate`, `message`, `split`, `tools`, `call`, `allocate`, plus the execution-lifecycle verbs) checks against the kernel's admission action keys one-to-one (Runtime RT-14, [ADR-0037](decisions/0037-autonomy-action-vocabulary-mapping.md)). A bare `call` is a model call; `call <Capability>` invokes that capability, a different action, so the two never merge (§4.3). `spend` resolves to the Budget stage, not autonomy. Besides the lifecycle verbs and a bare `call`, the kernel enforces `tools`, `call <Capability>`, `allocate`, `message <Agent>`, `split depth <= N`, `delegate depth <= N`, `ask by role <role>` and `run <Command>`. **Not yet enforced at runtime** are a `tools` rule with an effect filter, `message` without a recipient, `read <Workspace>`, `write <Workspace>` and an agent's own `spend` limit; the application's money budget is enforced. Deploying such an application reports each of these rules as "not enforced yet" rather than staying silent about it. A `deny` or `require approval` about tools that cannot be enforced stops the deployment instead ([ADR-0064](decisions/0064-rules-and-approval-for-one-tool-call.md)).

### 4.3 Composition: `trait` and `extends` [PROPOSED]

```aol
trait Cites {
  autonomy { deny publish where size(output.citations) == 0 }
  context  { read Team.shared limit 20k tokens }
}

agent Analyst with Cites, Concise { … }
agent SeniorAnalyst extends Analyst { model { require tier >= advanced } }
```

- An agent may include any number of traits and may `extends` at most one agent (Domain Model §4.1).
- Merge rules are designed to keep governance safe: `provides`/`uses` are unioned; **autonomy rules combine with "most restrictive wins"** (a `deny` from any trait cannot be overridden by an `allow` elsewhere); `model` requirements are conjoined; scalar settings in two sources with different values are a compile error unless the agent restates them.
- There is no record inheritance for data types (§5.4).

### 4.4 `capability` [PROPOSED]

```aol
public capability Summarize(text: Text, maxWords: Int = 200) -> Summary {
  effects none
  quality expected Faithfulness >= 0.9
  cost    estimate per 1k tokens
}
```

A capability is AOL's interface concept. Agents, tools (including MCP tools, through generated declarations), model offerings and external services can provide it. Effects use a fixed hierarchy: `none`, `read.internal`, `read.external`, `write.internal`, `write.external`, with an optional `irreversible` flag. Autonomy rules and policies refer to these effect classes.

### 4.5 `objective` [PROPOSED]

```aol
objective KeepFaqCurrent maintenance {
  holds   when FaqConsistency(faq, docs) >= 0.95
  check   every 1 day
  repair  by plan using [Writer, Reviewer] limit 5 work items
}

objective TriageTicket reactive {
  trigger on Ticket.Created where event.ticket.severity == high
  work triage = Triage(event.ticket) by SupportAnalyst
  outcome summary = triage.output
  deadline 15 min
}
```

- The kind (`achievement`, `maintenance`, `optimization`, `reactive`) is required.
- Decomposition is `work` declarations (declared), `plan by os`, or `plan by <Agent>` (agent-proposed), each with `limit`s on how much work may be generated. Planned work may only use capabilities that are declared or imported in the package; this keeps the planner inside the space the compiler has checked.
- Sub-objectives are nested `objective` declarations.

### 4.6 `work` and inferred dependencies (AOL-10) [PROPOSED]

```aol
work gather  = GatherFindings(topic) by Researcher
work compose = ComposeBrief(gather.output) by Writer
work review  = Review(compose.output) by Editor after legalCheck
```

- `work name = Capability(args) by Assignee` declares a work item template. `by` names an agent, a role, or `any` (let the resource manager choose any provider of the capability).
- Referencing `x.output` creates an **artifact dependency** on `x` (Domain Model §5.4). The compiler builds the dependency graph from these references and rejects cycles.
- `x.output` has type `Ref<A>`: a reference to the accepted, immutable artifact version, not a copy of its content. A `Ref<A>` is accepted wherever `A` is expected; the consumer reads the content through the context interface, which records provenance (Domain Model §7.4).
- In expressions, a work name such as `compose` denotes the declared **template**. A runtime work item exposes its template as `.template`, so a guard reads `event.workItem.template == compose`.
- `after x` adds a **completion dependency** when there is no data flow; `after x soft` adds a soft one.
- `accept Contract(args)` binds a quality gate to the item's `Submitted → Accepted` transition.
- `competing 3 select best by Contract(args)` declares competitive problem solving (multiple `competitor` assignments).

### 4.7 Other declarations [PROPOSED]

- **`space Name pattern { members …; protocol { … } }`** declares a collaboration space; the protocol section holds turn-taking, decision rule and termination rules.
- **`context Name scope <scope> { from …; share …; retain …; promote … when … }`** declares a context space and its policy. Promotion rules can require a gate: `promote ResearchFindings to application when accepted`.
- **`requires source docs: DocumentStore`** declares a binding the environment must supply (Domain Model §3.3); the compiler adds it to `requiredCapabilities`. **`requires role editor`** declares a human role that the environment maps to principals; approvals, waivers and notifications refer to roles, never to named people.
- **Model-based evaluators** are declared with a rubric and model requirements, so the compiler can check the independence of mandatory gates:

  ```aol
  evaluator Faithfulness(subject: Brief, findings: ResearchFindings) -> Score
    judged by model {
      rubric = """
        Score from 0 to 1 how well every factual sentence in the brief
        is supported by the findings.
        """
      model { require tier >= advanced }
    }
  ```
- **`config name: Type = default`** declares a value that deployments may override, which is the only way deployment configuration can affect the application (Domain Model §3.4).
- **`policy name { … }`** holds rules of the form `allow | deny | require approval <action> where <expr>`.

---

## 5. Type System (AOL-04)

### 5.1 Principles [LOCKED — ADR-0012]

- **Strong and static.** Every expression has a type known at compile time.
- **Nominal.** Two record types with the same fields are different types. `type A = B` declares an alias (the same type); `type A = B where …` declares a refinement (§5.3). This prevents a `Brief` from being silently accepted where an unrelated type with the same shape is expected.
- **No null.** Absence is `T?` (option) and must be handled explicitly.
- **Local type inference** inside expressions; declarations are always explicitly typed.
- **Schemas out.** Every data and artifact type has a deterministic JSON Schema projection, used for model structured output, MCP tools and APIs.

### 5.2 Built-in types [PROPOSED]

| Category | Types |
|---|---|
| Scalars | `Bool`, `Int`, `Decimal`, `Text`, `Id`, `Url`, `Timestamp`, `Date` |
| Quantities (with units) | `Duration`, `Money` (with currency), `Tokens`, `Percentage`, `Score` (decimal in 0..1), `Bytes` |
| Collections | `List<T>`, `Set<T>`, `Map<K, V>` |
| Option | `T?` |
| Natural language | `Instruction`, `Template(…)` (§7) |
| References | `Ref<A>` to an artifact version of type `A`, `Latest<A>` selector |
| Domain handles | `Agent`, `WorkItem`, `Objective`, `Event` subtypes, `Principal`, `Region`, … (read-only views used in expressions) |

Quantities are dimension-checked: `2 USD + 30 min` is a compile error, and `Money` values in different currencies cannot be added without an explicit conversion.

### 5.3 Refinements [PROPOSED]

`where` clauses attach predicates to types and fields:

```aol
type Probability = Decimal where value in 0.0..1.0
title: Text where size(title) <= 120
claims: List<Claim> where size(claims) in 3..50
```

In a type-level refinement, `value` names the value being refined. A refined type converts implicitly to its base type (`Probability` → `Decimal`); the reverse needs a checked conversion (`Probability.from(x)`, which returns `Probability?`). The built-in `Score` is defined this way in the standard library.

Refinements are checked statically for constants and at artifact publication at runtime (they become part of the artifact type's validation rules). A refinement predicate must be a total, pure expression (§6).

### 5.4 Data types, enums and unions [PROPOSED]

- `type` declares a record; `artifact` declares a record that is also an `ArtifactType`.
- `enum` declares a closed set of named values.
- `union` declares a tagged union: `union Verdict { Approved, Rejected(reason: Text), NeedsInfo(questions: List<Text>) }`. Pattern matching in expressions must be exhaustive.
- There is **no record subtyping**. Variation is modeled with unions or composition. This keeps schema evolution and JSON Schema projections predictable.

### 5.5 Generics [PROPOSED / OPEN]

Generic types are available from the standard library (`List<T>`, `Set<T>`, `Map<K, V>`, `Ref<A>`). Whether users can declare generic types and parameterized capabilities in the first edition is [OPEN] (§14, Q2). Parameterized **contracts** (`contract BriefAcceptance(findings: ResearchFindings) for Brief`) are supported, because they take values, not types.

### 5.6 Conformance checks [PROPOSED]

- An agent `provides C` only if it can be invoked with `C`'s input types and is declared to produce `C`'s output type.
- A `work` item's arguments must match the capability's parameter types; `x.output` has the output type of `x`'s capability.
- A contract `for T` can only be bound to work whose output is `T`.
- An evaluator's subject type must match the contract's subject type.

---

## 6. Expressions (AOL-05)

### 6.1 Role [PROPOSED]

Expressions appear in refinements, guards (`where`), policy conditions, success criteria, quality criteria and computed values. They are:

- **total**: they always terminate (no recursion, no unbounded iteration; collection functions iterate over finite values),
- **pure**: no side effects and no access to anything except their inputs,
- **deterministic**: same inputs, same result (time is an explicit input such as `event.occurredAt`, never an ambient call),
- **cost-bounded**: the compiler can compute an upper bound on evaluation cost, so admission can run them on the hot path.

### 6.2 Semantics and CEL [LOCKED — ADR-0035]

AOL expressions have **CEL (Common Expression Language)** semantics and use CEL's names for operators, macros and standard functions. The CSM stores each expression as a CEL **checked expression**, so any conformant CEL runtime with the AOL extension library can evaluate it. Agent OS owns its .NET parser, checker and evaluator, validated in CI against the CEL conformance suite. AOL adds only what CEL lacks, as declared CEL extensions: exact decimals, quantity types with dimension checking, `sum`/`min`/`max`/`distinct`, ranges, option chaining and `match`, each lowered to core CEL by the compiler.

### 6.3 Available operations [PROPOSED]

- Arithmetic, comparison, boolean logic, ranges (`in 3..50`), membership (`in [EU, UK]`).
- Field access with option safety (`a?.b`, `a ?? default`), lowered to CEL optional values.
- CEL macros and functions: `size`, `all`, `exists`, `exists_one`, `filter`, `map`, `contains`, `startsWith`, `endsWith`, `matches` (linear-time regex only).
- AOL extensions: `sum`, `min`, `max`, `distinct`, quantity literals (`2 USD`, `30 min`, `128k tokens`, `80%`).
- Pattern matching over unions: `match v { Approved -> 1.0, Rejected(_) -> 0.0, NeedsInfo(q) -> 0.5 }`.
- Calls to `evaluator`s and `capability`s are **not** expressions. They appear only in contract criteria and work declarations, where the OS runs them as governed operations.

---

## 7. Natural-Language Values (AOL-06)

Agent applications are full of natural language: roles, task instructions, rubrics, feedback. AOL treats this text as typed values, not as code and not as untyped strings.

### 7.1 `Instruction` and `Template` [LOCKED — ADR-0013]

- `Instruction` is text written by the application author and therefore **trusted**. `role` sections, rubric text and fixed task guidance are instructions.
- Instructions may be written inline or loaded from a file inside the package: `role from "prompts/writer.md"`. Both forms have the same type and are content-hashed and versioned with the package, so long prompts can be edited without touching AOL source and still cannot change without a new application version.
- `Template(params)` is an instruction with named, typed placeholders:

```aol
let rubric: Template(topic: Text, findings: ResearchFindings) = """
  Judge whether every factual sentence in the brief about {{topic}}
  is supported by the findings below.
  {{findings}}
  """
```

- Placeholders accept only declared, typed values. Interpolated values are inserted as **delimited data segments** marked with their provenance and trust level. The runtime's reasoning interface presents them to models as data to be analyzed, not as instructions to follow.

### 7.2 Why this matters [PROPOSED]

- **Prompt-injection resistance.** Content from web pages, documents or other agents never becomes part of an `Instruction` by string concatenation. The boundary between author intent and runtime data is in the type system, so the OS can enforce and audit it.
- **Provenance.** Every context entry an agent saw can be traced to its source (Domain Model §7.3).
- **Tooling.** Studio can lint instructions (length, missing placeholders, contradictions with autonomy rules), and instructions can be versioned and A/B-tested like any other definition.

Localization of instructions is [OPEN] (§14, Q9).

---

## 8. Reactive Rules and Commands (AOL-07)

### 8.1 Form [LOCKED form, PROPOSED details]

```aol
on <EventType> [where <expr>] {
  <command statement>*
}
```

- `<EventType>` names a catalog event (Domain Model §13) or an application-declared event. Wildcards are allowed within a family (`on QualityGate.*`).
- The `where` guard is an expression over `event`, the execution's read-only state and `config`.
- The body is a sequence of **command statements**. There is no assignment and no direct state change.

### 8.2 Command statements [PROPOSED]

| Statement | Command issued (Domain Model §13) |
|---|---|
| `activate <Objective>` | `ActivateObjective` |
| `propose work <name> = Cap(args) by X` | `ProposeWorkItem` |
| `assign <work> to <Agent>` | `AssignWork` |
| `request revision of <work> [with <Template>]` | `RequestRevision` |
| `switch <Agent> to profile <name>` | `SwitchAgentProfile` |
| `suspend` / `resume` / `cancel` `<target>` | Suspend/Resume/Cancel commands |
| `request approval from <principal> to <action>` | `RequestApproval` |
| `notify <principal> [with <Template>]` | Notification command |
| `emit <ApplicationEvent>(…)` | Publishes an application-defined event |
| `reoptimize [<scope>]` | Asks the resource manager to re-plan allocations |

The charter's illustrative `make Analyst.eligible` becomes either an inferred dependency (preferred) or an explicit `assign`.

### 8.3 Semantics [LOCKED — ADR-0004, ADR-0016]

- Reactions issue commands with origin `application` and pass the same admission checks as commands from agents or humans (DM-05). A reaction cannot do anything the application's policies forbid.
- Event delivery to reactions is at-least-once. The compiler derives each command's idempotency key from the reaction's identity, the statement's position in the reaction and the triggering event's ID, so a redelivered event has no extra effect.
- Declarations are order-independent (§3.1), so separate reactions to the same event have **no defined order**. Reactions whose commands could conflict on the same target (for example `cancel` and `assign` on the same work) are a compile-time error. When order matters, put the commands in one reaction; statements within a reaction are issued in order.
- A reaction may not trigger itself directly or through a statically visible chain of application events (compile-time cycle check). Runtime cycles through OS events are bounded by a per-execution reaction budget.

---

## 9. Imperative Extensions (AOL-08)

### 9.1 Model [LOCKED — ADR-0010]

Imperative code is written in a host language and attached to AOL through a typed declaration:

```aol
evaluator Readability(subject: Brief) -> Score
  implemented by dotnet "Acme.Research.Quality.ReadabilityEvaluator"
  effects none

extension capability ScoreLead(lead: Lead) -> LeadScore
  implemented by dotnet "Acme.Sales.LeadScoring"
  effects read.internal
  permissions [crm.read]
```

Extension points: evaluators, capabilities (custom tools), agent `behavior`, context resolvers, and custom planners or selection rules (later editions).

### 9.2 Generated bindings [PROPOSED]

The compiler generates host-language types and interfaces from the AOL declarations, so the implementation is checked by the host compiler:

```csharp
public sealed class ReadabilityEvaluator : IEvaluator<Brief, Score>
{
    public ValueTask<Score> EvaluateAsync(Brief subject, EvaluationContext context, CancellationToken ct)
        => ValueTask.FromResult(Score.From(ReadingEase.Compute(subject)));
}
```

.NET is the first host (Charter §12.2, §16). TypeScript and Python follow; how they are hosted (in-process, sidecar or WebAssembly) is [OPEN] (§14, Q4).

### 9.3 Rules [PROPOSED]

- Extensions run inside an agent execution environment or an evaluator sandbox and reach the OS only through the SDK interfaces (Charter §9). They cannot write state directly; they issue commands like everyone else.
- An extension declares its effects and permissions. The runtime enforces them, and the compiler checks that the declaring agent's or application's autonomy and policies allow them.
- An extension that declares `effects none` gets no network, file system or tool access.
- Extension builds are part of the package and recorded in the lock by content hash, so a package is reproducible.

---

## 10. Canonical Specification Model (AOL-09)

### 10.1 Definition [LOCKED — ADR-0011]

The **CSM** is the typed, language-independent representation of a compiled specification: a graph of definition objects (Domain Model §1.3) with their attributes and references. It is the single source of truth (Charter §6.3).

```
AOL text ──parse/check──►         ◄──edit ops── Visual Designer
                          CSM
SDK / API ──build/edit──►         ──serialize──► .aopkg (canonical JSON)
                           │
                           └──format──► AOL text
```

### 10.2 Properties [LOCKED — ADR-0011]

- **Stable declaration IDs.** Every declaration has an ID that survives renames and moves, so text and visual edits can be merged and history can follow a declaration.
- **Canonical serialization.** The CSM serializes to canonical JSON (sorted keys, normalized numbers and quantities) with a published, versioned schema. Two semantically equal specifications serialize to identical bytes, which makes content hashing and diffing reliable. YAML may be offered as an alternative view; neither format is the programming abstraction (Charter §6.3).
- **Trivia kept alongside.** Comments, doc comments and formatting hints are stored as attached trivia. A visual edit to one declaration does not destroy comments in others.
- **Layout kept separately.** Visual designer layout (positions, grouping) is stored outside the CSM so it never affects semantics or hashes.

### 10.3 Round-trip guarantees [LOCKED — ADR-0011]

1. `text → CSM → text` produces semantically identical text; with the formatter applied, it is byte-identical for already formatted input.
2. `CSM → text → CSM` produces an identical CSM.
3. Everything the visual designer can express is expressible in text and vice versa. Constructs the designer cannot edit natively (for example complex expressions) are shown as embedded text editors, never dropped.
4. Programmatic APIs edit the CSM through the same validated operations as the designer.

---

## 11. Compilation

### 11.1 Pipeline [PROPOSED]

| Stage | Input → Output | Key work |
|---|---|---|
| 1. Parse | Text → concrete syntax tree | Error-tolerant, incremental (for the IDE) |
| 2. Resolve | CST → bound AST | Module and import resolution against `package.lock` |
| 3. Type check | Bound AST → typed AST | Types, units, refinements, conformance (§5.6) |
| 4. Semantic validation | Typed AST → validated model | Domain invariants (§11.3) |
| 5. Lower | Validated model → CSM | Desugar sections, infer dependencies, merge traits, derive `requiredCapabilities` |
| 6. Derive | CSM → derived artifacts | JSON Schemas, subscription table, compiled policy bundle, host bindings |
| 7. Package | CSM + derived + extensions → `.aopkg` | Lock, content hashes, signatures (signing [OPEN]) |

The compiler is a library (`AgentOS.Language`, `AgentOS.Compiler`, Charter §12.2) used by the CLI, the language server, Studio and the deployment service. Deployment re-validates the CSM against the target environment (Domain Model §3.4); the compiler never needs environment access.

### 11.2 What the compiler does not do [PROPOSED]

It does not plan executions, choose models or estimate costs. Those are runtime decisions (Charter §4.2, §4.4). The compiler only guarantees that the specification is well-formed, internally consistent and safe to hand to the planner.

### 11.3 Static checks of domain invariants (AOL-11) [PROPOSED]

| Check | Domain Model rule |
|---|---|
| Hard work dependencies form a DAG | §5.4 |
| Sub-objective structure is a tree; child deadlines and static budgets fit parents | §5.1, §8.5 |
| Profiles and traits never widen autonomy; delegation rules cannot grant more than the delegator holds | §4.2, §6.4 |
| Every `provides`, `work` and contract binding type-conforms | §4.4, §10.1 |
| Every mandatory criterion has an evaluator for the right subject type | §10.1 |
| Mandatory gates can satisfy their independence requirement (e.g. a model evaluator is not pinned to the producer's model family) | §10.3 |
| Extensions' declared effects and permissions are allowed by the declaring scope | §11.3 |
| No secret value appears anywhere in the specification; secrets are only referenced by binding name | §11.3 |
| Reactions reference real events and do not form static cycles | §8.3 of this doc |
| Policies have no rule shadowed by a broader `deny` without a warning | §11.5 |
| Every `output` of the application is produced by some objective's `outcome` | §3.2 |

Checks that depend on the environment (capabilities resolvable, providers permitted, residency satisfiable) run at deployment.

### 11.4 Diagnostics [PROPOSED]

Diagnostics have stable codes (`AOL1234`), precise source spans and, for governance errors, an explanation in domain terms ("`Writer/fast` widens autonomy: `allow spend <= 5 USD` exceeds the base limit of 3 USD"). The same diagnostics appear in the CLI, the IDE and Studio.

---

## 12. Toolchain

### 12.1 CLI [PROPOSED]

| Command | Purpose |
|---|---|
| `aos new` | Create a package from a template |
| `aos check` | Parse, type check and validate |
| `aos fmt` | Canonical formatter |
| `aos test` | Run specification tests (§12.3) |
| `aos build` | Produce `.aopkg` |
| `aos run --local` | Run against a local single-node runtime with recorded or simulated providers |
| `aos publish` / `aos deploy` | Publish to a registry; deploy to an environment |
| `aos explain <decl>` | Show the CSM, derived dependencies and effective autonomy of a declaration |

### 12.2 IDE support [PROPOSED]

A language server built on the compiler library provides diagnostics, completion, go-to-definition across packages, rename (using stable declaration IDs), hover with effective autonomy and budgets, and a dependency-graph view. Studio uses the same server.

### 12.3 Specification tests (AOL-12) [PROPOSED]

`test` declarations check the specification without running agents:

- **Contract tests:** given fixture artifacts, a contract passes or fails on expected criteria (deterministic evaluators run; model evaluators use recorded responses).
- **Policy tests:** given a command, principal and state, admission allows, denies or requires approval.
- **Structure tests:** expected dependency order, effective autonomy of an agent, budget fit.
- **Scenario tests** (later edition): simulated executions with scripted agent outputs, feeding the Simulation Laboratory (Charter §14.7).

Tests are excluded from the deployed package but their results can be attached to it as evidence.

---

## 13. Language MVP Subset

Aligned with the domain model's MVP subset (Domain Model §14.1). The first compiler SHOULD support:

- `package.aol`, modules, imports, `public`, lock file.
- `type`, `enum`, `artifact`, `List`, `Map`, option types, quantities (`Money` single currency, `Tokens`, `Duration`, `Score`), refinements.
- `capability`, `agent` (with `role`, `provides`, `uses`, `model`, `autonomy` with `allow`/`deny`, `profile`), no `trait`/`extends` yet.
- `application` with `input`, `output`, `config`, `budget`, one `space` of pattern `directed`.
- `objective` of kind `achievement` with declared `work`, inferred dependencies and `after`.
- `contract`, `evaluator` (standard and .NET extensions), `remediate`.
- `on` reactions with the command statements `request revision`, `switch … to profile`, `notify`, `cancel`.
- `policy` with `allow`/`deny`.
- `test` with contract and policy tests.
- CLI: `check`, `fmt`, `test`, `build`, `run --local`. Basic language server (diagnostics, completion, go-to-definition).

Deferred: traits, unions and pattern matching, maintenance/optimization/reactive objectives, planned decomposition, `require approval`, context promotion rules, user generics, non-.NET extensions, visual designer round-trip (the CSM is built from day one so this does not need rework).

---

## 14. Open Questions

| # | Question | Resolve in |
|---|---|---|
| Q1 | Embed CEL directly, or implement an AOL-native evaluator with CEL-compatible semantics? | Resolved by [ADR-0035](decisions/0035-expression-language-cel.md): CEL semantics and checked AST, Agent OS–owned .NET evaluator; validation spike before compiler work |
| Q2 | User-defined generic types and parameterized capabilities in the first edition? | AOL Language Reference v0.1 |
| Q3 | Should AOL ever allow bounded imperative blocks inline, or keep all imperative code in host languages? | Revisit after MVP usage |
| Q4 | Hosting model for TypeScript/Python extensions (in-process, sidecar, WebAssembly) | Runtime Architecture — proposed in [03-runtime.md §8.6](03-runtime.md) |
| Q5 | Exact concrete syntax (keywords, separators, section names); a usability study with target developers | AOL Language Reference v0.1 |
| Q6 | Artifact type evolution rules and automated compatibility checking across versions | Application Packaging design |
| Q7 | Format and location of environment bindings and deployment overrides (AOL overlay files or deployment API only) | Runtime Architecture — proposed in [03-runtime.md §12.3](03-runtime.md) |
| Q8 | How planner-generated work is represented and checked when the planner composes capabilities in new ways | Objective & Collaboration Engine design |
| Q9 | Localization and variants of instructions | AOL Language Reference |
| Q10 | Formal semantics: whether to write an operational semantics for reactions and admission, and when | After MVP |
| Q11 | Package signing and supply-chain verification for `.aopkg` and extension binaries | Application Packaging design |
| Q12 | Generating AOL `capability` declarations automatically from MCP servers and OpenAPI specs | Capability & Tool Infrastructure design |
| Q13 | Final language name (AOL is provisional) | Product decision |

---

## 15. Traceability

| Requirement | Where addressed |
|---|---|
| Charter §6.1 Strong typing, objects, interfaces/contracts | §4, §5 |
| Charter §6.1 Composition over deep inheritance | §4.3, §5.4 |
| Charter §6.1 Declarative expressions, constraints and policies | §4.7, §6 |
| Charter §6.1 Reactive event declarations | §8 |
| Charter §6.1 Runtime bindings | §4.7 (`requires`, `config`), §4.2 (`model`) |
| Charter §6.1 Imperative extensions | §9 |
| Charter §6.1 Versioning and extensibility | §3.1, §3.4 |
| Charter §6.2 Hybrid programming model | §1.2, §9 |
| Charter §6.3 Canonical representation; YAML/JSON as serialization only | §10 |
| Charter §8.1 Events ≠ commands | §8.2 |
| Charter §13 No automatic permission inheritance | §4.2 default-deny autonomy, §9.3 |
| Domain Model DM-02 Immutable published definitions | §3.1 lock, §11.1 packaging |
| Domain Model DM-05 Admission of all commands | §8.3, §9.3 |
| Domain Model DM-06 Delegation never widens authority | §4.3, §11.3 |
| Domain Model DM-07 Independent mandatory gates | §2 example, §11.3 |
| Domain Model DM-11 Quality dominates cost | §4.2 (`require` vs `prefer`), §11.3 |
| Domain Model Q12 Keywords vs library types | §4.1 |

---

## Appendix A — Grammar Sketch (non-normative)

This sketch is the design's intended grammar. The grammar the compiler accepts today is in the [AOL language reference](../language/aol-reference.md#grammar).

```ebnf
module          = { docComment } "module" qualifiedName { import } { declaration } ;
import          = "import" qualifiedName [ "as" Name ] ;
declaration     = [ "public" ] ( typeDecl | enumDecl | unionDecl | artifactDecl
                | capabilityDecl | agentDecl | traitDecl | objectiveDecl
                | contractDecl | evaluatorDecl | policyDecl | applicationDecl
                | extensionDecl | letDecl | testDecl ) ;

letDecl         = "let" name ":" typeRef "=" expr ;    (* named constant, e.g. a Template *)

typeDecl        = "type" Name ( "=" typeRef [ refinement ] | "{" { field } "}" ) ;
artifactDecl    = "artifact" Name "{" { field } "}" ;
field           = name ":" typeRef [ "=" expr ] [ refinement ] ;
refinement      = "where" expr ;

capabilityDecl  = "capability" Name "(" [ params ] ")" "->" typeRef [ "{" { capMember } "}" ] ;
agentDecl       = "agent" Name [ "extends" Name ] [ "with" Name { "," Name } ] "{" { agentSection } "}" ;
agentSection    = roleSection (* "role" ( String | "from" String ) *) | providesSection | usesSection | modelSection
                | autonomySection | contextSection | profileSection | executionSection
                | behaviorSection ;
autonomySection = "autonomy" "{" { ruleKind action [ "where" expr ] } "}" ;
ruleKind        = "allow" | "deny" | "require" "approval" ;

applicationDecl = "application" Name "{" { appMember } "}" ;
appMember       = inputDecl | outputDecl | configDecl | requiresDecl | budgetSection
                | spaceDecl | contextDecl | objectiveDecl | reaction | policyDecl ;
objectiveDecl   = "objective" Name objectiveKind "{" { objectiveMember } "}" ;
objectiveKind   = "achievement" | "maintenance" | "optimization" | "reactive" ;
objectiveMember = workDecl | outcomeDecl | objectiveDecl | planDecl | triggerDecl
                | deadlineDecl | budgetSection ;
outcomeDecl     = "outcome" name "=" name "." "output" [ "accept" call ] ;
workDecl        = "work" name "=" call "by" assignee { workClause } ;
workClause      = "after" name [ "soft" ] | "accept" call | "competing" Int "select" "best" "by" call ;

reaction        = "on" eventPattern [ "where" expr ] "{" { commandStmt } "}" ;
contractDecl    = "contract" Name [ "(" params ")" ] "for" typeRef "{" { criterion } [ remediate ] "}" ;
criterion       = ( "require" | "advise" ) expr [ "independent" "by" independence ] ;
evaluatorDecl   = "evaluator" Name "(" params ")" "->" typeRef implementation ;
implementation  = "implemented" "by" host String { "effects" effect | "permissions" list }
                | "judged" "by" "model" "{" { rubricStmt | modelSection } "}" ;
testDecl        = "test" String "{" { givenStmt | expectStmt } "}" ;
```

## Appendix B — Reserved Keywords (proposed)

`accept`, `activate`, `advise`, `after`, `agent`, `allow`, `application`, `approval`, `artifact`, `assign`, `autonomy`, `behavior`, `budget`, `by`, `cancel`, `capability`, `config`, `context`, `contract`, `deny`, `depends`, `edition`, `effects`, `emit`, `enum`, `evaluator`, `expect`, `extends`, `extension`, `fail`, `given`, `implemented`, `import`, `independent`, `input`, `judged`, `let`, `match`, `model`, `module`, `notify`, `objective`, `on`, `outcome`, `output`, `package`, `plan`, `policy`, `prefer`, `profile`, `propose`, `provides`, `public`, `remediate`, `request`, `require`, `requires`, `resume`, `role`, `space`, `suspend`, `switch`, `test`, `trait`, `type`, `union`, `uses`, `version`, `where`, `with`, `work`.

Words used only inside a particular section (for example `holds`, `check`, `repair`, `every`, `trigger`, `deadline`, `limit`, `members`, `protocol`, `share`, `retain`, `promote`, `warn`, `revise`, `escalate`, `max`, `competing`, `select`, `soft`) are **contextual keywords**: reserved inside that section and usable as ordinary names elsewhere.
