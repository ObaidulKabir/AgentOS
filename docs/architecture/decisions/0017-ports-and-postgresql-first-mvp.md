# 0017 — Infrastructure behind ports; the MVP runs on PostgreSQL plus object storage

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Runtime RT-09 (§15.1), §15.3, §16; Charter §16 |

## Context

The charter says technology should follow the domain architecture, names PostgreSQL and object storage as candidates, and requires that FlowOS may be reused but not become a mandatory dependency (Charter §16). The MVP needs a small, operable footprint, while later scale may need specialized infrastructure.

## Decision

1. Every infrastructure dependency sits behind a **port** with a defined contract: state store, event log and outbox, Event Fabric, artifact store, step journal, timer service, secrets, host provisioning.
2. The MVP implements the state store, event log, outbox, Event Fabric, step journal and timers on **PostgreSQL**, and artifacts on **S3-compatible object storage** (filesystem for local development).
3. A dedicated broker or other specialized store is introduced only when measured load requires it, through a new ADR, and must preserve the guarantees of ADR-0003 and ADR-0016.
4. FlowOS components may implement ports. No FlowOS type, schema or API may appear in the Agent OS domain, the command and event contracts, the AEE interfaces or the public APIs. Each reuse is recorded in its own ADR with a fallback plan.

## Alternatives considered

- **Broker-first architecture (separate log from day one).** Scales further, but splits the state-and-event transaction (ADR-0003) and adds operational load before it is needed.
- **Adopt FlowOS as the runtime base.** Faster start, but couples Agent OS's domain and public contracts to another product.

## Consequences

- The MVP is one database plus object storage, which makes local development, self-hosting and testing simple.
- PostgreSQL throughput becomes the first scaling limit; partitioning and archival are the first remedies.
- Port contracts must be specified carefully enough that a second implementation is realistic.
