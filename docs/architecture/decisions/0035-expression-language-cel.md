# 0035 — AOL expressions use CEL semantics and CEL's checked AST, with an Agent OS–owned .NET evaluator

| Field | Value |
|---|---|
| Status | Accepted; spike run on a representative subset, full cel-spec conformance run still pending (see below) |
| Date | 2026-11-28 |
| Affects | AOL AOL-05 (§6), §5.2, §11; resolves AOL Q1; supports ADR-0004, ADR-0010, ADR-0011 |

## Context

AOL expressions appear in refinements, guards, policies, success criteria and quality thresholds. ADR-0010 requires them to be total, pure, deterministic and cost-bounded, and ADR-0004 puts them on the admission hot path in the .NET kernel. ADR-0011 requires a canonical representation in the CSM that Studio, the compiler and other tools share.

CEL (Common Expression Language) was designed for exactly this kind of use (policy and guard evaluation that is non-Turing-complete and bounded in cost). It has a specification and an executable **conformance test suite**, plus official implementations for Go, Java and C++. There is **no official .NET implementation**. Several community .NET implementations exist (for example Celly, Cel.Core, Cel.NET, TELUS cel-net, Cel.Compiled and CelDotNet), with varying maturity and self-reported conformance and performance.

### Requirements

| # | Requirement | Source |
|---|---|---|
| E1 | Total, pure, deterministic, statically cost-bounded | ADR-0010, AOL §6.1 |
| E2 | Fast evaluation in the .NET kernel during admission | ADR-0004 |
| E3 | Static type checking integrated with AOL's nominal types, options, refinements and unions | ADR-0012 |
| E4 | Units of measure (Money, Tokens, Duration, Percentage, Score) and exact decimal arithmetic | ADR-0012 |
| E5 | A stable, canonical, serializable representation in the CSM | ADR-0011 |
| E6 | Evaluable outside the kernel (Studio in the browser, policy simulation, non-.NET hosts) | ADR-0011, AOL §12 |
| E7 | A way to prove correctness and behave identically across implementations | — |
| E8 | Acceptable long-term maintenance and supply-chain risk on a governance-critical path | — |

## Options

| Option | E1 | E2 | E3–E4 | E5 | E6 | E7 | E8 |
|---|---|---|---|---|---|---|---|
| **A. Embed a community .NET CEL library as-is** | ✓ | ✓ | Partial: extension support varies; decimals and units would be custom anyway | ✓ (if it exposes checked AST) | ✓ (CEL elsewhere) | ✓ (conformance suite) | ✗ Third-party, pre-1.0 or single-maintainer libraries on the governance hot path |
| **B. CEL semantics and checked AST, Agent OS–owned .NET evaluator** | ✓ | ✓ | ✓ through declared CEL extensions | ✓ | ✓ | ✓ | ✓ We own it; scope is bounded because the language is small |
| **C. AOL-native expression language** | ✓ | ✓ | ✓ | ✓ | ✗ Nothing else can evaluate it | ✗ No conformance suite; we define semantics alone | Medium: we own it, but also own all design risk |

## Decision

**Option B.**

1. **Semantics.** AOL expressions have CEL semantics. CEL's type system, operators, macros (`all`, `exists`, `exists_one`, `filter`, `map`) and standard functions (`size`, `contains`, `startsWith`, `endsWith`, `matches`) are used **with CEL's names**. AOL adds only what CEL lacks.
2. **Representation.** The CSM stores every expression as a **CEL checked expression** (the parsed and type-checked AST format defined by the CEL specification), serialized canonically. Any conformant CEL runtime can therefore evaluate a compiled AOL expression, given the AOL extension library.
3. **AOL extensions** are declared as standard CEL extensions, so they are portable and testable:
   - `aol.decimal` exact decimal type (CEL has no decimal); all `Money` arithmetic is decimal.
   - Quantity types `aol.Money`, `aol.Tokens`, `aol.Percentage`, `aol.Score`, `aol.Bytes` with dimension-checked operators. `Duration` uses CEL's built-in duration. Quantity literals (`2 USD`, `30 min`, `128k tokens`, `80%`) are surface syntax that lowers to typed constructor calls.
   - Collection helpers CEL lacks: `sum`, `min`, `max`, `distinct`.
   - Range membership (`x in 3..50`), option chaining and defaults (`a?.b`, `a ?? d`, mapped to CEL optional values), and exhaustive `match` over AOL unions, all lowered to core CEL by the compiler.
4. **Cost bounds.** The compiler computes a static cost estimate for every expression and rejects expressions above the admission cost budget. The evaluator also enforces a runtime cost limit as a backstop.
5. **Implementation.** Agent OS owns a .NET parser, checker and evaluator in `AgentOS.Language`. A community library may be used as a starting point or reference if its licence permits and it passes the spike criteria below, but the shipped evaluator is maintained by Agent OS.
6. **Conformance.** The CEL conformance suite runs in CI. The pass rate is published; any deviation is documented and justified. AOL extensions get their own conformance tests in the same format.
7. **Other hosts.** Studio and non-.NET tools may use another conformant CEL runtime plus the AOL extension library, or a WebAssembly build of the Agent OS evaluator.

## Validation spike (before compiler work)

| Check | Exit criterion | Status |
|---|---|---|
| Conformance of candidate starting points (at least Celly, Cel.Core family and TELUS cel-net) | At least one passes ≥ 95% of the core conformance suite; otherwise build from the specification | **Partially run.** All three packages restored from NuGet and driven through an 18-case hand-written stand-in for the conformance categories (not the official suite, which needs Go/Bazel/gRPC). Celly and TELUS Cel: 18/18. Cel.Core family: 15/18, with the 3 gaps traced to this spike's harness using dictionary binding rather than the family's required POCO property binding (confirmed correct once bound that way). The **official** suite has not been run yet — see findings. |
| Extension model | Decimal and quantity types and dimension-checked operators implementable without forking core semantics | Not yet run |
| Admission performance | p99 evaluation of a representative compiled policy bundle under 50 µs on reference hardware | **Met.** Steady-state (compile once, evaluate many): Celly 1.76 µs/eval, TELUS Cel 4.06 µs/eval, Cel.Core family 0.09 µs/eval — all far under the 50 µs target |
| Cost estimation | Static estimates within a factor of two of measured cost on the spike's test set | Not yet run |

Full results: [spikes/cel-spike/SPIKE-FINDINGS.md](../../../spikes/cel-spike/SPIKE-FINDINGS.md) (analysis) and [spikes/cel-spike/REPORT.md](../../../spikes/cel-spike/REPORT.md) (regenerable raw output). **Before compiler work starts**, run the actual cel-spec conformance suite against Celly (the strongest candidate found: clean dictionary-binding API, full correctness on the tested subset, good latency, and an existing static-cost-estimation surface that maps onto this ADR's cost-bound requirement). If no candidate clears the official suite, the parser, checker and evaluator are written from the specification. The decision itself (Option B) does not change either way.

## Alternatives considered

Options A and C above.

## Consequences

- AOL expression syntax follows CEL naming (`size(x)`, not `count(x)` or `length(x)`); AOL examples are updated accordingly.
- Developers who know CEL from Kubernetes, Envoy or Google Cloud policies can read AOL expressions immediately.
- Agent OS takes on a bounded but real engineering task: a CEL parser, checker, evaluator and cost estimator in .NET, plus tracking the CEL specification.
- Compiled policies can be evaluated by tools outside the kernel without reimplementing AOL.

## Sources

- [CEL conformance test suites](https://godoc.org/github.com/google/cel-spec/tests)
- [cel-go](https://gitHub.com/google/cel-go)
- [Celly (NuGet)](https://nuget.org/packages/Celly), [Cel.Core (NuGet)](https://www.nuget.org/packages/cel.core), [Cel.NET (GitHub)](https://github.com/rayokota/cel.net), [Cel (TELUS, NuGet)](https://www.nuget.org/packages/Cel), [Cel.Compiled (NuGet)](https://www.nuget.org/packages/Cel.Compiled), [CelDotNet (NuGet)](https://www.nuget.org/packages/CelDotNet)
- [What is CEL? (csharp-cel docs)](https://suhdev.github.io/csharp-cel/concepts/what-is-cel)
