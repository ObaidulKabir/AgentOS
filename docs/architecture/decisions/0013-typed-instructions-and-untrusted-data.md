# 0013 — Natural-language instructions are typed values; interpolated runtime data is marked untrusted

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | AOL AOL-06 (§7); Runtime §8.4 standard reasoning loop |

## Context

Agent applications contain a great deal of natural language: roles, task guidance, rubrics, feedback. If author instructions and runtime data (web pages, documents, other agents' outputs) are joined as plain strings, any content an agent reads can try to take control of it (prompt injection), and the audit trail cannot say what was intended and what was data.

## Decision

1. `Instruction` is text written by the application author and is **trusted**. Roles, rubrics and fixed task guidance are instructions.
2. `Template(params)` is an instruction with named, typed placeholders. Only declared, typed values may be interpolated.
3. Interpolated values are inserted as **delimited data segments** that carry provenance and trust level. The runtime presents them to models as data to analyse, not as instructions to follow.
4. Runtime content never becomes part of an `Instruction` by string concatenation. There is no language operation that converts untrusted data into an instruction.
5. Instructions may be written inline (`"""…"""`) or in a file that is part of the package (`role from "prompts/writer.md"`). Both forms are the same type, are content-hashed into the package and are versioned with it.

## Alternatives considered

- **Plain strings with conventions.** Nothing to enforce or audit.
- **Prompts managed outside the package (prompt registry).** Easy to edit, but then a prompt can change without the application version changing, which breaks ADR-0002.

## Consequences

- The type system draws the trust boundary, so the runtime can enforce it and audits can show it.
- Delimiting data does not make models immune to injection; it reduces the risk and makes it visible. Gateways and evaluators may add further defences.
- Non-developers can edit long prompts in package files without touching AOL source. Edits still go through versioning and review.
