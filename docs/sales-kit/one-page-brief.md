# Agent OS — One-Page Brief

**Governed, budgeted, and explainable multi-agent applications — self-hosted or local, under Apache-2.0.**

## The problem

Teams building with large language models move quickly in prototypes, then stall before production because auditors, security reviewers, and finance owners ask four questions that prompt chains and agent frameworks cannot answer reliably:

1. **Cost control:** What stops a looping agent from burning through the monthly model budget?
2. **Governance:** How do we enforce what an agent may call, delegate, or publish — and prove that every action was checked?
3. **Quality:** How do we verify output quality independently before work is accepted, and trigger bounded revision when it fails?
4. **Auditability & recovery:** If a host crashes mid-run, do we repeat paid calls? Can we explain *why* an agent step did what it did without exposing raw customer text?

## What Agent OS provides

Agent OS separates **what an application wants done** from **how agents execute it safely**:

- **Declarative applications (AOL):** Define agents, capabilities, autonomy rules, money/token budgets, collaboration spaces, reactions, and quality contracts in one checked `.aol` file compiled to a content-addressed `.aopkg`.
- **Single kernel admission pipeline:** Every execution start, model call, tool call, delegation, artifact publication, and timer passes through one ordered admission pipeline (authentication, permissions, state validity, autonomy, policy, budget reservation/settlement, and apply).
- **Hard and soft budgets:** Reserve estimated cost and tokens *before* each model call, settle actual usage afterward, react at soft thresholds (such as switching an agent to a cheaper profile), and hard-stop calls that would exceed the cap.
- **Independent quality gates:** Evaluate outputs cheapest-first with deterministic evaluators and independent L2 model judges from a different model family, with bounded remediation (`revise`, `escalate model`, `fail`) and journaled verdicts.
- **Durable execution & Explain API:** Every step, model call, tool call, and event is journaled to PostgreSQL 18 so host restarts resume without repeating paid calls. The Explain API answers *why* any step acted as it did while withholding prompt, answer, and tool text.
- **No lock-in, no phoning home:** Licensed under Apache-2.0. Works with OpenAI-compatible and native Anthropic Messages providers, MCP tools, and offline/air-gapped networks. Sends nothing to Agent OS's makers.

## How teams start

| Stage | What you run | Time to first run |
|---|---|---|
| **Local trial** | `aos` CLI (`.NET` 10 tool or self-contained binary for Windows, macOS, Linux) with recorded answers at zero cost | Minutes |
| **Single-machine self-hosted** | `agentos-api` container image + PostgreSQL 18 via `infra/compose.yaml` over HTTPS with OIDC bearer tokens | ~15 minutes |
| **Focused pilot (4–6 weeks)** | One real customer application, customer's own model keys, pre-agreed success criteria written as an AOL quality contract, and a written final report of what ran, what it cost, and what passed | 4–6 weeks |

## Learn more

- **Run the Market Brief demo on one machine:** [docs/operations/single-machine.md](../operations/single-machine.md)
- **Watch the recorded demo:** [market-brief-demo-recording.cast](market-brief-demo-recording.cast) ([transcript](market-brief-demo-transcript.md))
- **Security & architecture:** [security-questionnaire.md](security-questionnaire.md) · [architecture-overview.md](architecture-overview.md)
