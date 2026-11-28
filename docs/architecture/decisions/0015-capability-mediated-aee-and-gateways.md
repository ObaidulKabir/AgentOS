# 0015 — Agents reach the world only through the AEE supervisor and two gateways

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Runtime RT-06 (§8.1–8.2), RT-07 (§9), §13.3 |

## Context

The charter requires agent sandboxing, network and tool restrictions, secrets management and separation of provider connection resolution from inference (Charter §11.3, §13). Model and tool calls are where money is spent, data leaves the system and credentials are needed.

## Decision

1. Agent code (the standard reasoning loop or a `behavior` extension) talks **only** to its AEE supervisor, through the eight OS interfaces (Reasoning, Context, Memory, Tool, Collaboration, Artifact, Resource, Governance). It has no direct network, provider, tool or OS-service access.
2. The supervisor presents a short-lived, execution-bound **instance token** on every call. Revoking a grant takes effect on the next call.
3. All model calls go through the **Inference Gateway**; all tool calls go through the **Tool Gateway**. The gateways hold credentials, meter usage and commit it to budgets, enforce residency, egress and rate policies, and record calls to the step journal.
4. Agent code, AEEs, events, journals, context and artifacts never contain secret values. Gateways resolve secrets at call time and redact them from recorded requests.
5. The Resource Manager resolves provider connections; the Inference Gateway only executes calls (ADR-0008).

The isolation technology used for each AEE (in-process, container, micro-VM) is not part of this decision; it stays proposed (Runtime RT-10) pending a security review.

## Alternatives considered

- **Agents call providers and tools directly with scoped credentials.** Fewer hops, but metering, policy and secret handling would be spread across every agent implementation.
- **One combined gateway.** Fewer services, but model and tool traffic have different protocols, failure modes and scaling profiles.

## Consequences

- One extra network hop per call; negligible next to model latency.
- The gateways are critical-path services and must be highly available and horizontally scalable.
- Provider- and tool-specific code is confined to gateway adapters.
