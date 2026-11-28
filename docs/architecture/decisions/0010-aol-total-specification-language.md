# 0010 — AOL is a total, pure specification language; imperative code lives in host-language extensions

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | AOL AOL-01 (§1.2), AOL-08 (§9), §6.1; Runtime §8.6 |

## Context

The charter locks a hybrid model: declarative definitions plus imperative extensions (Charter §6.2). It leaves open how much computation the language itself allows. A general-purpose language would be familiar, but the compiler, admission, the planner and the visual designer all need to reason about specifications without running them.

## Decision

1. AOL's declarative core has **no** unbounded loops, recursion, mutable variables, I/O or exceptions. Every expression is total, pure, deterministic and cost-bounded.
2. Imperative logic is written in host languages and attached through AOL declarations with typed signatures, declared effects and declared permissions (`implemented by dotnet "…"`). .NET is the first host.
3. The compiler generates typed host-language bindings from AOL declarations, so implementations are checked by the host compiler.
4. Extensions run sandboxed, reach the OS only through SDK interfaces, and change state only through admitted commands (ADR-0004).

Whether AOL may ever allow bounded imperative blocks inline stays open (AOL Q3) and would need a new ADR.

## Alternatives considered

- **General-purpose language with an agent library.** Familiar, but specifications cannot be statically validated, visually edited or safely evaluated during admission.
- **Embedded DSL in C#/TypeScript.** Good tooling from day one, but the specification becomes whatever the host program computes at runtime, and multi-language support fragments.
- **YAML/JSON configuration.** Ruled out by the charter as the programming abstraction (Charter §6.3).

## Consequences

- Static validation, safe admission-time evaluation and full visual editing are possible.
- Developers will sometimes need an extension for logic that would be one line in a general language. MVP usage should be measured (how often extensions are needed and for what) and fed back into the standard library.
- Generated bindings must be kept stable across AOL editions.
