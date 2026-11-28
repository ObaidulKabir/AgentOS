# CEL candidate spike — findings and recommendation

| Field | Value |
|---|---|
| Spike for | [ADR-0035](../../docs/architecture/decisions/0035-expression-language-cel.md) |
| Date run | 2026-11-28 |
| Raw output | [REPORT.md](REPORT.md) (regenerate with `dotnet run -c Release -- run` in this folder) |
| Environment | .NET 10.0.404, Windows, Release build |

## What was actually tested

Three .NET packages named as candidates in ADR-0035 were pulled from NuGet.org and driven through a hand-written set of 18 expressions covering arithmetic, comparison, string, list, map/filter/exists/all macros, ternary and field access — the same feature categories as the official cel-spec "simple" conformance suite, but **not that suite itself** (it needs a gRPC ConformanceService plus Go/Bazel tooling to drive, which was out of scope for a same-day spike). Two measurements were taken: semantic correctness against expected results, and evaluation latency, both as a cold loop (parse + compile + eval, repeated) and as a steady-state loop (compile once, then evaluate 200,000 times) — the steady-state number is what matters against ADR-0035's 50 µs admission-latency target, since a compiled policy bundle is evaluated repeatedly, not re-parsed on every admission check.

## Results

| Candidate | NuGet package(s) | Representative-subset correctness | Steady-state latency | Binding shape |
|---|---|---|---|---|
| **Celly** 1.2.1 | `Celly` | 18/18 | 1.76 µs/eval | Plain `IReadOnlyDictionary<string, object>` |
| **TELUS Cel** 0.3.3 | `Cel` | 18/18 | 4.06 µs/eval | Plain `IDictionary<string, object>` |
| **Cel.Core family** | `Cel.Core` 1.0.3 + `Cel.Parser` 1.0.3 + `Cel.Compiled` 0.0.10 | 15/18 (18/18 once bound the way the library actually wants — see below) | 0.09 µs/eval | Compiled member-access expression on a real, exact-case-matched POCO property; dictionary binding is explicitly rejected |

All three evaluate the representative subset correctly and all three are comfortably under the 50 µs steady-state target (by one to two orders of magnitude), so **latency does not distinguish them** at this scale.

### Why the Cel.Core family scored 15/18 initially

It is not a correctness gap. Three test cases use a variable (`x`), and this family's `CelCompileOptions.AddSchemaMember` only accepts a direct `.NET` member access (`ctx => ctx.X`), rejecting a dictionary indexer with the explicit message *"Schema member selectors must be direct member accesses like 'x => x.Payload'."* A follow-up check bound the same expression to a real `PocoContext.X` property and it evaluated correctly — and about 20× faster than Celly, because `CelCompiler.CompileProgram` compiles straight to a .NET delegate via expression trees. It also required the CEL identifier to match the property's exact case (`X`, not `x`); no camelCase/snake_case normalization applies on this path.

### Other observations

- The `Cel.Core` family ships across three separately versioned packages (`1.0.3` / `1.0.3` / `0.0.10`), and `Cel.Compiled` bundles an embedded rule-builder GUI namespace (`Cel.Compiled.Gui.*`) inside what is otherwise a runtime evaluation package — an odd packaging choice for something meant to sit on a kernel hot path.
- **Celly** already exposes a `Checking.CostEstimator` / `ICostEstimator` / `CostEstimate` API (`CelEnv.EstimateCost(ast, estimator)`). That is close to what ADR-0035 asks the AOL compiler to compute itself (a static cost bound per expression) and is a useful reference even though Agent OS owns its own evaluator.
- Neither dictionary-binding candidate (Celly, TELUS Cel) requires the variable shape to be known at compile time; the Cel.Core family does. AOL already knows every expression's variable types from the CSM, so that constraint would not actually be a problem for the shipped evaluator — it only made this spike's generic, hand-written harness more awkward for that one candidate.

## Recommendation

This satisfies ADR-0035's first exit criterion in spirit — **Celly and TELUS Cel each pass the representative subset at 18/18** — but not to the letter: the official cel-spec conformance suite was not run, only a hand-written stand-in for it. **Before compiler work begins**, run the actual cel-spec conformance suite (Go/Bazel + gRPC ConformanceService) against at least Celly, since it is the strongest starting point found here: single-package dictionary-binding API, full correctness on this subset, good steady-state latency, a compatible licence to check, and an existing cost-estimation surface. If it clears conformance, it is the recommended **reference implementation** to build the Agent OS–owned evaluator from or against (per ADR-0035 Option B — Agent OS still owns and ships its own evaluator either way). If it does not clear conformance, build from the CEL specification directly; this spike found no candidate so superior that the ADR's fallback should be abandoned.

Either way, the **admission-performance exit criterion is met**: every candidate's steady-state evaluation is well under 50 µs, so this is not a blocking risk for Phase 2–3 planning.

## What remains before this spike criterion is fully closed

- [ ] Run the real cel-spec conformance suite against Celly (and TELUS Cel as a fallback).
- [ ] Confirm Celly's and TELUS Cel's licences are compatible with Agent OS's distribution model.
- [ ] Prototype the AOL extensions (exact decimals, quantity types, `sum`/`min`/`max`/`distinct`) against whichever reference is chosen, per ADR-0035 §"Validation spike" criterion 2.
