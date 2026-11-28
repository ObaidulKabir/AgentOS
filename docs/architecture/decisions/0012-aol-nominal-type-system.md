# 0012 — AOL uses a nominal type system with refinements, units and no null

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | AOL AOL-04 (§5) |

## Context

The charter locks a strongly typed language (Charter §3, §6.1). Types in AOL describe artifacts exchanged between agents, capability contracts and the quantities that budgets and SLOs control. A structural system would interoperate more easily with JSON Schemas from MCP tools and external APIs; a nominal one is safer.

## Decision

1. Record types are **nominal**: two types with the same fields are different types. `type A = B` is an alias; `type A = B where …` is a refinement.
2. There is **no record subtyping**; variation uses unions or composition.
3. **No null**: absence is `T?` and must be handled explicitly.
4. **Refinements** (`where` predicates) constrain types and fields; they are checked statically for constants and at artifact publication at runtime. Refined types convert implicitly to their base type; narrowing is a checked conversion.
5. **Quantities carry units** (`Money` with currency, `Duration`, `Tokens`, `Percentage`, `Score`, `Bytes`) and are dimension-checked.
6. Every data and artifact type has a deterministic JSON Schema projection.
7. Interoperability with structurally typed external schemas is achieved by **generating** AOL declarations from them (MCP, OpenAPI), not by making AOL structural. Generation is a required toolchain feature (AOL Q12).

## Alternatives considered

- **Structural typing.** Easier interop, but an unrelated type with the same shape would be accepted silently, for example a draft passed where an accepted brief is expected.
- **Gradual or dynamic typing.** Faster prototyping; loses the static guarantees that governance checks depend on.

## Consequences

- Importing external tools needs a generation step, which must be smooth enough that developers do not hand-write declarations.
- Schema evolution rules for nominal artifact types still need design (AOL Q6).
- User-defined generics remain open (AOL Q2).
