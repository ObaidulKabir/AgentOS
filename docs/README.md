# Agent OS — Architecture Documentation

Agent OS is a declarative, event-driven, objective-oriented operating environment for developing, executing, coordinating and governing intelligent applications.

## Learning

| Document | What it is |
|---|---|
| [AOL guide](language/aol-guide.md) | The language the compiler implements today, with examples you can check, test, and run |
| [AOL language reference](language/aol-reference.md) | The exact syntax the compiler accepts: the grammar, every keyword, and every error code with its cause, fix and an example |
| [Run Agent OS on one machine](operations/single-machine.md) | Install the server with Docker Compose, over HTTPS, and run the Market Brief demo with a token |
| [Sales kit](sales-kit/README.md) | One-page brief, recorded Market Brief demo, security questionnaire answers, architecture overview, and release review checklist |
| [Release notes](releases/README.md) | What changed in each version, and what to do before an upgrade |
| [Release dry run](operations/release-dry-run.md) | How to run the release workflow without publishing and verify all channels on clean runners |

## Documents

| # | Document | Status | Roadmap phase |
|---|---|---|---|
| 00 | [Architecture & Vision Charter](architecture/00-charter.md) | v1.0 — Foundational direction established | — |
| 01 | [Domain Model Specification](architecture/01-domain-model.md) | v0.2 — All 11 core decisions locked | Phase 1 |
| 02 | [AOL Language Architecture](architecture/02-aol-language.md) | v0.4 — 8 of 12 decisions locked | Phases 2–3 |
| 03 | [Runtime Architecture](architecture/03-runtime.md) (kernel, AEE, state & event infrastructure) | v0.4 — 11 of 14 decisions locked; build-vs-adopt resolved; RT-14 proposed ([ADR-0037](architecture/decisions/0037-autonomy-action-vocabulary-mapping.md)) | Phases 4–5 |
| 04 | [Context OS Architecture](architecture/04-context-os.md) | v0.4 — 11 of 13 decisions locked | Phase 7 (MVP subset from Phase 4) |
| 05 | [Intelligent Resource & Quality Architecture](architecture/05-resource-quality.md) (incl. ModelLattice integration) | v0.4 — All 13 core decisions locked | Phases 8–10 |
| — | [Architecture Decision Records](architecture/decisions/README.md) | ADR-0001 to ADR-0036 accepted (0035, 0036 pending validation spikes); 0037 proposed | — |

## Delivery

| Document | Status |
|---|---|
| [MVP Build Plan](delivery/mvp-build-plan.md) | v0.1 — Milestone M0 scaffolded 2026-11-28: repo, solution, CI, architecture tests and telemetry plumbing in place; both validation spikes run at toy scale and passing (see `spikes/`) |
| [Owner decisions for the first public release](delivery/owner-decisions.md) | Prepared 2026-12-22, awaiting the owner: seven open questions from ADR-0054 with options and a recommendation each |

## Repository

The codebase scaffold from the [MVP Build Plan](delivery/mvp-build-plan.md) §5 lives at the repository root: `src/` (project shells for every workstream), `tests/AgentOS.ArchitectureTests` (enforces the port-boundary rule below), `db/migrations` (convention, no runner yet), `infra/` (the disposable PostgreSQL compose file the spikes and future tests use), and `spikes/` (the two M0 validation spikes, each with its own `README.md`, `SPIKE-FINDINGS.md` and regenerable `REPORT.md`).

## Conventions

- Every normative section is marked **[LOCKED]**, **[PROPOSED]** or **[OPEN]**. Only an ADR can change a locked decision or lock a proposed one.
- Later documents refine the charter and the domain model; they must not silently change them. Each document ends with an open-questions table and a traceability table back to the charter.
- Diagrams use Mermaid so they stay in version control as text.

## Licence

Agent OS is licensed under the [Apache License, Version 2.0](../LICENSE). You may use, change and distribute it, including commercially, under its terms. See [NOTICE](../NOTICE) for the copyright notice. The licence does not grant use of the Agent OS name or logo (Apache License 2.0, section 6). The choice is recorded in [ADR-0054](architecture/decisions/0054-how-agent-os-is-distributed.md). [ADR-0059](architecture/decisions/0059-open-core.md) keeps it open source, plans paid add-ons in a separate repository, and asks outside contributors to sign a contributor licence agreement ([CONTRIBUTING.md](../CONTRIBUTING.md) says how).
