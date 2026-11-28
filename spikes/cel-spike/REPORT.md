# CEL candidate spike — results

Run at: 2026-11-28T14:16:54.9256028Z

Representative subset of CEL feature categories (not the official cel-spec conformance suite — see ADR-0035).

## Celly

| Category | Expr | Expected | Actual | Match | Error |
|---|---|---|---|---|---|
| arithmetic | `1 + 2 * 3` | 7 | 7 (Int64) | ✅ |  |
| arithmetic | `10 / 3` | 3 | 3 (Int64) | ✅ |  |
| arithmetic | `2.5 + 1.5` | 4 | 4 (Double) | ✅ |  |
| comparison | `5 > 3 && 2 < 4` | true | true (Boolean) | ✅ |  |
| comparison | `x >= 1` | true | true (Boolean) | ✅ |  |
| string | `'hello ' + 'world'` | "hello world" | "hello world" (String) | ✅ |  |
| string | `size('hello')` | 5 | 5 (Int64) | ✅ |  |
| string | `'hello'.contains('ell')` | true | true (Boolean) | ✅ |  |
| string | `'hello'.startsWith('he')` | true | true (Boolean) | ✅ |  |
| list | `size([1, 2, 3])` | 3 | 3 (Int64) | ✅ |  |
| list | `[1, 2, 3][1]` | 2 | 2 (Int64) | ✅ |  |
| list | `3 in [1, 2, 3]` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].all(x, x > 0)` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].exists(x, x == 2)` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].map(x, x * 2) == [2, 4, 6]` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].filter(x, x > 1) == [2, 3]` | true | true (Boolean) | ✅ |  |
| ternary | `x > 0 ? 'pos' : 'nonpos'` | "pos" | "pos" (String) | ✅ |  |
| field | `claims.size() >= 3` | true | true (Boolean) | ✅ |  |

**Result:** 18/18 passed. Approx **34.6 µs/eval** over 10000 evals (harness re-parses and re-compiles each call — this measures cold per-call cost, not a tuned steady-state program; see note below).

## TELUS Cel

| Category | Expr | Expected | Actual | Match | Error |
|---|---|---|---|---|---|
| arithmetic | `1 + 2 * 3` | 7 | 7 (Int64) | ✅ |  |
| arithmetic | `10 / 3` | 3 | 3 (Int64) | ✅ |  |
| arithmetic | `2.5 + 1.5` | 4 | 4 (Double) | ✅ |  |
| comparison | `5 > 3 && 2 < 4` | true | true (Boolean) | ✅ |  |
| comparison | `x >= 1` | true | true (Boolean) | ✅ |  |
| string | `'hello ' + 'world'` | "hello world" | "hello world" (String) | ✅ |  |
| string | `size('hello')` | 5 | 5 (Int32) | ✅ |  |
| string | `'hello'.contains('ell')` | true | true (Boolean) | ✅ |  |
| string | `'hello'.startsWith('he')` | true | true (Boolean) | ✅ |  |
| list | `size([1, 2, 3])` | 3 | 3 (Int32) | ✅ |  |
| list | `[1, 2, 3][1]` | 2 | 2 (Int64) | ✅ |  |
| list | `3 in [1, 2, 3]` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].all(x, x > 0)` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].exists(x, x == 2)` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].map(x, x * 2) == [2, 4, 6]` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].filter(x, x > 1) == [2, 3]` | true | true (Boolean) | ✅ |  |
| ternary | `x > 0 ? 'pos' : 'nonpos'` | "pos" | "pos" (String) | ✅ |  |
| field | `claims.size() >= 3` | true | true (Boolean) | ✅ |  |

**Result:** 18/18 passed. Approx **164.4 µs/eval** over 10000 evals (harness re-parses and re-compiles each call — this measures cold per-call cost, not a tuned steady-state program; see note below).

## Cel.Core family

| Category | Expr | Expected | Actual | Match | Error |
|---|---|---|---|---|---|
| arithmetic | `1 + 2 * 3` | 7 | 7 (Int64) | ✅ |  |
| arithmetic | `10 / 3` | 3 | 3 (Int64) | ✅ |  |
| arithmetic | `2.5 + 1.5` | 4 | 4 (Double) | ✅ |  |
| comparison | `5 > 3 && 2 < 4` | true | true (Boolean) | ✅ |  |
| comparison | `x >= 1` | true | (threw) | ❌ | ArgumentException: Schema member selectors must be direct member accesses like 'x => x.Payload'. (Parameter 'selector') |
| string | `'hello ' + 'world'` | "hello world" | "hello world" (String) | ✅ |  |
| string | `size('hello')` | 5 | 5 (Int64) | ✅ |  |
| string | `'hello'.contains('ell')` | true | true (Boolean) | ✅ |  |
| string | `'hello'.startsWith('he')` | true | true (Boolean) | ✅ |  |
| list | `size([1, 2, 3])` | 3 | 3 (Int64) | ✅ |  |
| list | `[1, 2, 3][1]` | 2 | 2 (Int64) | ✅ |  |
| list | `3 in [1, 2, 3]` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].all(x, x > 0)` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].exists(x, x == 2)` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].map(x, x * 2) == [2, 4, 6]` | true | true (Boolean) | ✅ |  |
| macro | `[1, 2, 3].filter(x, x > 1) == [2, 3]` | true | true (Boolean) | ✅ |  |
| ternary | `x > 0 ? 'pos' : 'nonpos'` | "pos" | (threw) | ❌ | ArgumentException: Schema member selectors must be direct member accesses like 'x => x.Payload'. (Parameter 'selector') |
| field | `claims.size() >= 3` | true | (threw) | ❌ | ArgumentException: Schema member selectors must be direct member accesses like 'x => x.Payload'. (Parameter 'selector') |

**Result:** 15/18 passed. Approx **4.6 µs/eval** over 10000 evals (harness re-parses and re-compiles each call — this measures cold per-call cost, not a tuned steady-state program; see note below).

## Steady-state throughput (compile once, evaluate many)

This is the number that matters against ADR-0035's 50 µs p99 admission-evaluation target: a compiled policy bundle is evaluated repeatedly, not re-parsed per call.

| Candidate | µs/eval (steady-state) | Meets 50 µs target |
|---|---|---|
| Celly | 1.76 | ✅ |
| TELUS Cel | 4.06 | ✅ |
| Cel.Core family | 0.09 | ✅ |

## Cel.Core family: binding fairness check

Bound the way the library actually wants (a real POCO property, not a dictionary): **✅ worked**. PocoContext.X bound via AddSchemaMember; 'X >= 1 && X < 10' evaluated correctly against X=5. Note: the CEL identifier had to match the .NET property name's exact case ('X', not 'x') — no camelCase/snake_case normalization was applied on this path.

## Notes

- This harness recompiles the expression on every iteration of the throughput loop. A real admission path (ADR-0004) would compile once per policy bundle and evaluate many times, which is cheaper and is the number that actually matters for the 50 µs p99 target in ADR-0035's spike criteria. This number is a conservative upper bound, not the final admission-latency measurement.
- "Cel.Core family" required per-test-case schema wiring (see CelCoreRunner.cs) because it binds variables to compiled member-access expressions rather than a free-form dictionary. That is a real ergonomic and API-shape difference worth weighing against Celly's and TELUS Cel's plain-dictionary binding.
- None of these candidates were run against the official cel-spec conformance test suite in this spike (that requires a gRPC ConformanceService plus Go/Bazel tooling). The pass/fail numbers above are against the hand-written subset in TestCase.cs only.
