# 0048 — Transport fallback tries the next offering as a new admitted model call

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-12-18 |
| Affects | Runtime §9.2 (Inference Gateway fallback); Resource & Quality §3.1 (step timescale); ADR-0014 (journal before send); ADR-0026 (transport fallback only at step time) |
| Builds on | [ADR-0014](0014-journal-before-external-calls.md), [ADR-0015](0015-gateways-hold-credentials.md), [ADR-0026](0026-two-stage-selection-and-allocation-timescales.md), [ADR-0038](0038-pluggable-offering-sources.md) |
| Work item | DevWeave `AOS-W-PROVIDER-FALLBACK-CHAIN` (requirement `AOS-REQ-SECOND-PROVIDER-FALLBACK`, fallback half) |

## Context

Runtime §9.2 says the Inference Gateway applies a binding's fallback chain on transport failures and provider outages. Today `OpenAiCompatibleInferenceGateway` turns every non-cancellation failure into an `InferenceException`, and `StandardLoop` records that failure against the single journaled offering. There is no chain, and a second `BeginModelCall` is refused while the previous call has no content.

The fallback half of `AOS-REQ-SECOND-PROVIDER-FALLBACK` requires: when a provider answers 5xx or times out and a fallback is configured, the call moves to the next offering; the call record names who answered and why it moved; with no fallback left the call fails and the execution stays resumable; and each fallback call is admitted, journaled and budgeted like any other call.

## Decision

1. **Fallback is a new admitted model call, not a silent gateway rewrite.** After a transport failure is journaled with `RecordModelCallFailure`, the runner may `BeginModelCall` for the next offering as turn *n*+1. Admission, reservation and the event log treat that call like any other (ADR-0014).
2. **Only transport failures move the chain.** HTTP 5xx, provider timeout, and unreachable network errors are transport failures. Client errors (4xx), empty answers and malformed bodies stay on the same offering's retry budget and do not advance the chain.
3. **The chain comes from the offerings projection.** Each offering may declare `fallbackChain`: an ordered list of other offering ids. `OfferingCatalog` reads it from the offerings file; `ModelLatticeAdapter` copies ModelLattice's `fallback_chain` into that field when present. A pinned run with no catalog has no fallback.
4. **An open failed call may be followed by the next turn.** `AcceptsTurn` allows turn *n*+1 when the prior turn has no content and `FailedAttempts > 0`. Money committed for budget no longer counts the reservation of an abandoned earlier open turn once a later turn exists for the same work item.
5. **The completion names the offering that answered.** `CompleteModelCall` still requires the journaled offering of the open turn, so after a fallback begin that offering is the one recorded on `ModelCall.Completed`. The prior failure's reason is why the chain moved.

## Alternatives considered

- **Gateway-only retry that returns a different `OfferingId`.** Rejected: AC-3 requires each fallback call to be admitted, journaled and budgeted; a silent rewrite would bypass admission and leave the journal naming the first offering.
- **Replace the open journal's offering in place.** Rejected: it would erase the failed attempt's offering from the stream and make resume harder to explain.

## Consequences

- `WorkStep` carries the fallback ids from the offerings catalog.
- `InferenceException` says whether the failure is a transport failure so the runner can decide.
- Tool-turn and plain completions share the same fallback rules.
- Quality-driven escalation remains out of scope (ADR-0026): this is transport fallback only.
